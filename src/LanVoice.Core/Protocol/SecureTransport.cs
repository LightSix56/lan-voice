using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace LanVoice.Core.Protocol;

/// <summary>
/// Mutual Password-Authenticated Key Exchange (SPAKE2 over NIST P-256 + PBKDF2-SHA256 + HKDF-SHA256)
/// eliminating offline password brute-force oracles, paired with a full-duplex AES-256-GCM record stream.
/// </summary>
public static class SecureTransport
{
    public const int KeyBytes = 32;
    public const int SaltBytes = 16;
    public const int NonceBytes = 16;
    public const int ProofBytes = 32;
    public const int PublicKeyBytes = 65; // Uncompressed NIST P-256: 0x04 || X(32) || Y(32)
    public const int Pbkdf2Iterations = 100_000;

    private static readonly byte[] HandshakeMagic = "LV5\0"u8.ToArray();
    private const int ClientInitBytes = 4 + NonceBytes; // 20: Magic(4) + ClientNonce(16)
    private const int ServerChallengeRestBytes = PublicKeyBytes + NonceBytes + SaltBytes; // 97: Y(65) + ServerNonce(16) + RoomSalt(16)
    private const int ClientFinishBytes = PublicKeyBytes + ProofBytes; // 97: X(65) + ClientProof(32)

    private const byte StatusOk = 0;
    private const byte StatusBadPassword = 1;
    private const byte StatusRateLimited = 2;

    private static readonly char[] ReadableAlphabet = "abcdefghjkmnpqrstuvwxyz23456789".ToCharArray();

    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltBytes);

    public static byte[] GenerateVoiceKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    /// <summary>Generates an unbiased readable 12-character room password (e.g. k7m2-p9x4-q3w8, ~59.5 bits of entropy).</summary>
    public static string GenerateReadablePassword()
    {
        Span<char> chars = stackalloc char[14];
        Span<byte> rnd = stackalloc byte[1];
        int limit = (256 / ReadableAlphabet.Length) * ReadableAlphabet.Length; // 248 for alphabet length 31
        int dst = 0;
        for (int i = 0; i < 12; i++)
        {
            if (i > 0 && i % 4 == 0)
                chars[dst++] = '-';

            byte sample;
            do
            {
                RandomNumberGenerator.Fill(rnd);
                sample = rnd[0];
            } while (sample >= limit);

            chars[dst++] = ReadableAlphabet[sample % ReadableAlphabet.Length];
        }
        return new string(chars);
    }

    public static byte[] DeriveRoomPsk(string? password, ReadOnlySpan<byte> roomSalt)
    {
        byte[] pwdBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
        return Rfc2898DeriveBytes.Pbkdf2(pwdBytes, roomSalt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeyBytes);
    }

    public static async Task<EncryptedRecordStream> HandshakeClientAsync(
        Stream rawStream,
        string? password,
        CancellationToken ct)
    {
        byte[] clientNonce = RandomNumberGenerator.GetBytes(NonceBytes);
        byte[] clientInit = new byte[ClientInitBytes];
        HandshakeMagic.CopyTo(clientInit, 0);
        clientNonce.CopyTo(clientInit, 4);

        await rawStream.WriteAsync(clientInit, ct).ConfigureAwait(false);
        await rawStream.FlushAsync(ct).ConfigureAwait(false);

        byte[] statusBuf = new byte[1];
        if (!await ReadExactOrEofAsync(rawStream, statusBuf, ct).ConfigureAwait(false))
            throw new IOException("Хост закрыл соединение при рукопожатии.");

        if (statusBuf[0] == StatusRateLimited)
            throw new AuthenticationException("Слишком много неудачных попыток входа. Подождите минуту.");
        if (statusBuf[0] != StatusOk)
            throw new InvalidDataException("Неподдерживаемый ответ сервера при шифровании.");

        byte[] serverRest = new byte[ServerChallengeRestBytes];
        if (!await ReadExactOrEofAsync(rawStream, serverRest, ct).ConfigureAwait(false))
            throw new IOException("Хост закрыл соединение при рукопожатии.");

        var serverY = Spake2P256.DecodePoint(serverRest.AsSpan(0, PublicKeyBytes));
        byte[] roomPsk = DeriveRoomPsk(password, serverRest.AsSpan(PublicKeyBytes + NonceBytes, SaltBytes));
        var (wScalar, wBytes) = Spake2P256.DerivePasswordScalar(roomPsk);
        CryptographicOperations.ZeroMemory(roomPsk);

        ECDiffieHellman? ecdh = null;
        Spake2P256.AffinePoint clientXPoint;
        try
        {
            while (true)
            {
                ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                var xG = Spake2P256.ExportPublicPoint(ecdh);
                var wM = Spake2P256.ScalarMul(wScalar, Spake2P256.GeneratorM);
                clientXPoint = Spake2P256.Add(xG, wM);
                if (!clientXPoint.IsInfinity)
                    break;
                ecdh.Dispose();
            }

            byte[] clientXBytes = Spake2P256.EncodePoint(clientXPoint);
            var wN = Spake2P256.ScalarMul(wScalar, Spake2P256.GeneratorN);
            var unblindedY = Spake2P256.Add(serverY, Spake2P256.Negate(wN));
            if (unblindedY.IsInfinity)
            {
                CryptographicOperations.ZeroMemory(wBytes);
                throw new AuthenticationException("Неверный пароль комнаты.");
            }

            byte[] sharedSecret = Spake2P256.DeriveNativeEcdhSecret(ecdh, unblindedY);
            var (c2sKey, s2cKey, expectedServerProof, clientProof) = DeriveSessionMaterial(
                clientInit,
                statusBuf[0],
                serverRest.AsSpan(0, PublicKeyBytes),
                serverRest.AsSpan(PublicKeyBytes, NonceBytes),
                serverRest.AsSpan(PublicKeyBytes + NonceBytes, SaltBytes),
                clientXBytes,
                clientNonce,
                sharedSecret,
                wBytes);

            CryptographicOperations.ZeroMemory(sharedSecret);
            CryptographicOperations.ZeroMemory(wBytes);

            byte[] clientFinish = new byte[ClientFinishBytes];
            clientXBytes.CopyTo(clientFinish, 0);
            clientProof.CopyTo(clientFinish, PublicKeyBytes);

            await rawStream.WriteAsync(clientFinish, ct).ConfigureAwait(false);
            await rawStream.FlushAsync(ct).ConfigureAwait(false);

            byte[] authResult = new byte[1];
            if (!await ReadExactOrEofAsync(rawStream, authResult, ct).ConfigureAwait(false))
            {
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(s2cKey);
                throw new IOException("Хост закрыл соединение до подтверждения входа.");
            }

            if (authResult[0] == StatusRateLimited)
            {
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(s2cKey);
                throw new AuthenticationException("Слишком много неудачных попыток входа. Подождите минуту.");
            }
            if (authResult[0] != StatusOk)
            {
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(s2cKey);
                throw new AuthenticationException("Неверный пароль комнаты.");
            }

            byte[] serverProof = new byte[ProofBytes];
            if (!await ReadExactOrEofAsync(rawStream, serverProof, ct).ConfigureAwait(false))
            {
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(s2cKey);
                throw new IOException("Хост закрыл соединение при подтверждении ключа.");
            }

            if (!CryptographicOperations.FixedTimeEquals(serverProof, expectedServerProof))
            {
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(s2cKey);
                throw new AuthenticationException("Неверный пароль комнаты.");
            }

            return new EncryptedRecordStream(rawStream, writeKey: c2sKey, readKey: s2cKey);
        }
        finally
        {
            ecdh?.Dispose();
        }
    }

    public static async Task<EncryptedRecordStream?> HandshakeServerAsync(
        Stream rawStream,
        byte[] roomSalt,
        byte[] roomPsk,
        IPAddress? remoteAddress,
        AuthRateLimiter? rateLimiter,
        CancellationToken ct)
    {
        if (rateLimiter != null && remoteAddress != null && rateLimiter.IsBlocked(remoteAddress))
        {
            try
            {
                await rawStream.WriteAsync(new[] { StatusRateLimited }, ct).ConfigureAwait(false);
                await rawStream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch { }
            return null;
        }

        byte[] clientInit = new byte[ClientInitBytes];
        if (!await ReadExactOrEofAsync(rawStream, clientInit, ct).ConfigureAwait(false))
            return null;

        if (!clientInit.AsSpan(0, 4).SequenceEqual(HandshakeMagic))
            return null;

        var (wScalar, wBytes) = Spake2P256.DerivePasswordScalar(roomPsk);

        ECDiffieHellman? ecdh = null;
        Spake2P256.AffinePoint serverYPoint;
        try
        {
            while (true)
            {
                ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
                var yG = Spake2P256.ExportPublicPoint(ecdh);
                var wN = Spake2P256.ScalarMul(wScalar, Spake2P256.GeneratorN);
                serverYPoint = Spake2P256.Add(yG, wN);
                if (!serverYPoint.IsInfinity)
                    break;
                ecdh.Dispose();
            }

            byte[] serverYBytes = Spake2P256.EncodePoint(serverYPoint);
            byte[] serverNonce = RandomNumberGenerator.GetBytes(NonceBytes);

            // ServerChallenge contains NO password proof: Y is uniformly blinded by random y*G,
            // so an unauthenticated client gets zero offline password-cracking oracle.
            byte[] serverChallenge = new byte[1 + ServerChallengeRestBytes];
            serverChallenge[0] = StatusOk;
            serverYBytes.CopyTo(serverChallenge, 1);
            serverNonce.CopyTo(serverChallenge, 1 + PublicKeyBytes);
            roomSalt.CopyTo(serverChallenge, 1 + PublicKeyBytes + NonceBytes);

            await rawStream.WriteAsync(serverChallenge, ct).ConfigureAwait(false);
            await rawStream.FlushAsync(ct).ConfigureAwait(false);

            byte[] clientFinish = new byte[ClientFinishBytes];
            if (!await ReadExactOrEofAsync(rawStream, clientFinish, ct).ConfigureAwait(false))
            {
                rateLimiter?.RecordFailure(remoteAddress);
                CryptographicOperations.ZeroMemory(wBytes);
                return null;
            }

            byte[] sharedSecret;
            try
            {
                var clientX = Spake2P256.DecodePoint(clientFinish.AsSpan(0, PublicKeyBytes));
                var wM = Spake2P256.ScalarMul(wScalar, Spake2P256.GeneratorM);
                var unblindedX = Spake2P256.Add(clientX, Spake2P256.Negate(wM));
                if (unblindedX.IsInfinity)
                    throw new CryptographicException("Invalid SPAKE2 client point.");
                sharedSecret = Spake2P256.DeriveNativeEcdhSecret(ecdh, unblindedX);
            }
            catch (CryptographicException)
            {
                rateLimiter?.RecordFailure(remoteAddress);
                CryptographicOperations.ZeroMemory(wBytes);
                return null;
            }

            var (c2sKey, s2cKey, serverProof, expectedClientProof) = DeriveSessionMaterial(
                clientInit,
                StatusOk,
                serverYBytes,
                serverNonce,
                roomSalt,
                clientFinish.AsSpan(0, PublicKeyBytes),
                clientInit.AsSpan(4, NonceBytes),
                sharedSecret,
                wBytes);

            CryptographicOperations.ZeroMemory(sharedSecret);
            CryptographicOperations.ZeroMemory(wBytes);

            if (!CryptographicOperations.FixedTimeEquals(clientFinish.AsSpan(PublicKeyBytes, ProofBytes), expectedClientProof))
            {
                rateLimiter?.RecordFailure(remoteAddress);
                CryptographicOperations.ZeroMemory(c2sKey);
                CryptographicOperations.ZeroMemory(s2cKey);
                try
                {
                    await rawStream.WriteAsync(new[] { StatusBadPassword }, ct).ConfigureAwait(false);
                    await rawStream.FlushAsync(ct).ConfigureAwait(false);
                }
                catch { }
                return null;
            }

            rateLimiter?.RecordSuccess(remoteAddress);
            byte[] serverFinish = new byte[1 + ProofBytes];
            serverFinish[0] = StatusOk;
            serverProof.CopyTo(serverFinish, 1);
            await rawStream.WriteAsync(serverFinish, ct).ConfigureAwait(false);
            await rawStream.FlushAsync(ct).ConfigureAwait(false);

            return new EncryptedRecordStream(rawStream, writeKey: s2cKey, readKey: c2sKey);
        }
        finally
        {
            ecdh?.Dispose();
        }
    }

    private static (byte[] C2SKey, byte[] S2CKey, byte[] ServerProof, byte[] ClientProof) DeriveSessionMaterial(
        ReadOnlySpan<byte> clientInit,
        byte serverStatus,
        ReadOnlySpan<byte> serverY,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> roomSalt,
        ReadOnlySpan<byte> clientX,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> wBytes)
    {
        Span<byte> transcript = stackalloc byte[ClientInitBytes + 1 + PublicKeyBytes + NonceBytes + SaltBytes + PublicKeyBytes];
        int pos = 0;
        clientInit.CopyTo(transcript[pos..]); pos += clientInit.Length;
        transcript[pos++] = serverStatus;
        serverY.CopyTo(transcript[pos..]); pos += serverY.Length;
        serverNonce.CopyTo(transcript[pos..]); pos += serverNonce.Length;
        roomSalt.CopyTo(transcript[pos..]); pos += roomSalt.Length;
        clientX.CopyTo(transcript[pos..]);

        Span<byte> transcriptHash = stackalloc byte[32];
        SHA256.HashData(transcript, transcriptHash);

        Span<byte> ikm = stackalloc byte[sharedSecret.Length + wBytes.Length];
        sharedSecret.CopyTo(ikm);
        wBytes.CopyTo(ikm[sharedSecret.Length..]);

        Span<byte> hkdfSalt = stackalloc byte[NonceBytes * 2];
        clientNonce.CopyTo(hkdfSalt);
        serverNonce.CopyTo(hkdfSalt[NonceBytes..]);

        Span<byte> masterKey = stackalloc byte[KeyBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, masterKey, hkdfSalt, "LanVoice-v5-spake2-master"u8);

        byte[] c2sKey = new byte[KeyBytes];
        byte[] s2cKey = new byte[KeyBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, c2sKey, hkdfSalt, "LanVoice-v5-c2s"u8);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, s2cKey, hkdfSalt, "LanVoice-v5-s2c"u8);

        Span<byte> serverProofInput = stackalloc byte[11 + 32];
        "server-auth"u8.CopyTo(serverProofInput);
        transcriptHash.CopyTo(serverProofInput[11..]);
        byte[] serverProof = HMACSHA256.HashData(masterKey, serverProofInput);

        Span<byte> clientProofInput = stackalloc byte[11 + 32];
        "client-auth"u8.CopyTo(clientProofInput);
        transcriptHash.CopyTo(clientProofInput[11..]);
        byte[] clientProof = HMACSHA256.HashData(masterKey, clientProofInput);

        CryptographicOperations.ZeroMemory(ikm);
        CryptographicOperations.ZeroMemory(masterKey);

        return (c2sKey, s2cKey, serverProof, clientProof);
    }

    /// <summary>
    /// NIST P-256 group operations for SPAKE2 password blinding (M, N nothing-up-my-sleeve points),
    /// delegating ephemeral secret scalar multiplication to OS-native constant-time <see cref="ECDiffieHellman"/>.
    /// </summary>
    internal static class Spake2P256
    {
        public readonly record struct AffinePoint(BigInteger X, BigInteger Y, bool IsInfinity)
        {
            public static AffinePoint Infinity => new(BigInteger.Zero, BigInteger.Zero, true);
        }

        private static readonly BigInteger P = ParseUnsignedHex("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff");
        private static readonly BigInteger A = P - 3;
        private static readonly BigInteger B = ParseUnsignedHex("5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b");
        private static readonly BigInteger OrderN = ParseUnsignedHex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");
        private static readonly BigInteger SqrtExp = (P + 1) >> 2; // P = 3 (mod 4)

        // Nothing-up-my-sleeve generators derived deterministically via SHA-256 try-and-increment with unknown discrete logs.
        public static readonly AffinePoint GeneratorM = HashToCurve("LanVoice-SPAKE2-P256-M-v1");
        public static readonly AffinePoint GeneratorN = HashToCurve("LanVoice-SPAKE2-P256-N-v1");

        private static BigInteger ParseUnsignedHex(string hex) =>
            new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);

        private static BigInteger Mod(BigInteger v)
        {
            var r = v % P;
            return r.Sign < 0 ? r + P : r;
        }

        private static BigInteger ModInv(BigInteger v) => BigInteger.ModPow(Mod(v), P - 2, P);

        public static bool IsOnCurve(AffinePoint pt)
        {
            if (pt.IsInfinity)
                return false;
            if (pt.X.Sign < 0 || pt.X >= P || pt.Y.Sign < 0 || pt.Y >= P)
                return false;
            var lhs = Mod(pt.Y * pt.Y);
            var rhs = Mod(Mod(pt.X * pt.X) * pt.X + A * pt.X + B);
            return lhs == rhs;
        }

        private static AffinePoint HashToCurve(string label)
        {
            byte[] labelBytes = Encoding.ASCII.GetBytes(label);
            byte[] input = new byte[labelBytes.Length + 4];
            labelBytes.CopyTo(input, 0);
            for (uint ctr = 0; ctr < 10_000; ctr++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(input.AsSpan(labelBytes.Length), ctr);
                byte[] digest = SHA256.HashData(input);
                var x = new BigInteger(digest, isUnsigned: true, isBigEndian: true);
                if (x.IsZero || x >= P)
                    continue;
                var rhs = Mod(Mod(x * x) * x + A * x + B);
                var y = BigInteger.ModPow(rhs, SqrtExp, P);
                if (Mod(y * y) == rhs)
                {
                    if (!y.IsEven)
                        y = P - y;
                    var pt = new AffinePoint(x, y, false);
                    if (IsOnCurve(pt))
                        return pt;
                }
            }
            throw new CryptographicException("Failed to derive SPAKE2 generator.");
        }

        public static (BigInteger Scalar, byte[] CanonicalBytes) DerivePasswordScalar(ReadOnlySpan<byte> roomPsk)
        {
            // Expand to 48 bytes (384 bits) before reducing mod (OrderN - 1) so bias is < 2^-128 (RFC 9382).
            Span<byte> wide = stackalloc byte[48];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, roomPsk, wide, default, "LanVoice-v5-spake2-w"u8);
            var raw = new BigInteger(wide, isUnsigned: true, isBigEndian: true);
            CryptographicOperations.ZeroMemory(wide);
            var w = (raw % (OrderN - 1)) + 1;
            byte[] canonical = ToFixed32BigEndian(w);
            return (w, canonical);
        }

        public static AffinePoint Negate(AffinePoint pt) =>
            pt.IsInfinity ? pt : new AffinePoint(pt.X, pt.Y.IsZero ? BigInteger.Zero : P - pt.Y, false);

        public static AffinePoint Add(AffinePoint p1, AffinePoint p2)
        {
            if (p1.IsInfinity) return p2;
            if (p2.IsInfinity) return p1;

            if (p1.X == p2.X)
            {
                if (Mod(p1.Y + p2.Y).IsZero || p1.Y.IsZero)
                    return AffinePoint.Infinity;

                var numDbl = Mod(3 * Mod(p1.X * p1.X) + A);
                var denDbl = ModInv(2 * p1.Y);
                var lamDbl = Mod(numDbl * denDbl);
                var x3Dbl = Mod(lamDbl * lamDbl - 2 * p1.X);
                var y3Dbl = Mod(lamDbl * (p1.X - x3Dbl) - p1.Y);
                return new AffinePoint(x3Dbl, y3Dbl, false);
            }

            var num = Mod(p2.Y - p1.Y);
            var den = ModInv(p2.X - p1.X);
            var lam = Mod(num * den);
            var x3 = Mod(lam * lam - p1.X - p2.X);
            var y3 = Mod(lam * (p1.X - x3) - p1.Y);
            return new AffinePoint(x3, y3, false);
        }

        public static AffinePoint ScalarMul(BigInteger k, AffinePoint pt)
        {
            // Jacobian coordinates for fast scalar multiplication with only 1 modular inversion at the end.
            if (pt.IsInfinity || k.Sign <= 0)
                return AffinePoint.Infinity;

            BigInteger rx = BigInteger.Zero, ry = BigInteger.One, rz = BigInteger.Zero; // infinity: Z = 0
            BigInteger qx = pt.X, qy = pt.Y, qz = BigInteger.One;

            int bits = (int)k.GetBitLength();
            for (int i = bits - 1; i >= 0; i--)
            {
                (rx, ry, rz) = JacobianDouble(rx, ry, rz);
                if (!((k >> i) & BigInteger.One).IsZero)
                    (rx, ry, rz) = JacobianAddAffine(rx, ry, rz, qx, qy);
            }

            if (rz.IsZero)
                return AffinePoint.Infinity;

            var zInv = ModInv(rz);
            var zInv2 = Mod(zInv * zInv);
            var zInv3 = Mod(zInv2 * zInv);
            return new AffinePoint(Mod(rx * zInv2), Mod(ry * zInv3), false);
        }

        private static (BigInteger X, BigInteger Y, BigInteger Z) JacobianDouble(BigInteger x1, BigInteger y1, BigInteger z1)
        {
            if (z1.IsZero || y1.IsZero)
                return (BigInteger.Zero, BigInteger.One, BigInteger.Zero);

            var z2 = Mod(z1 * z1);
            var m = Mod(3 * Mod((x1 - z2) * (x1 + z2))); // since A = -3 on P-256: 3*X^2 + A*Z^4 = 3*(X - Z^2)*(X + Z^2)
            var y2 = Mod(y1 * y1);
            var s = Mod(4 * x1 * y2);
            var x3 = Mod(m * m - 2 * s);
            var y4 = Mod(y2 * y2);
            var y3 = Mod(m * (s - x3) - 8 * y4);
            var z3 = Mod(2 * y1 * z1);
            return (x3, y3, z3);
        }

        private static (BigInteger X, BigInteger Y, BigInteger Z) JacobianAddAffine(BigInteger x1, BigInteger y1, BigInteger z1, BigInteger x2, BigInteger y2)
        {
            if (z1.IsZero)
                return (x2, y2, BigInteger.One);

            var z1z1 = Mod(z1 * z1);
            var u2 = Mod(x2 * z1z1);
            var s2 = Mod(y2 * Mod(z1 * z1z1));

            if (x1 == u2)
            {
                if (y1 != s2)
                    return (BigInteger.Zero, BigInteger.One, BigInteger.Zero);
                return JacobianDouble(x1, y1, z1);
            }

            var h = Mod(u2 - x1);
            var hh = Mod(h * h);
            var hhh = Mod(h * hh);
            var r = Mod(s2 - y1);
            var v = Mod(x1 * hh);

            var x3 = Mod(r * r - hhh - 2 * v);
            var y3 = Mod(r * (v - x3) - y1 * hhh);
            var z3 = Mod(z1 * h);
            return (x3, y3, z3);
        }

        public static AffinePoint ExportPublicPoint(ECDiffieHellman ecdh)
        {
            var p = ecdh.ExportParameters(includePrivateParameters: false);
            if (p.Q.X == null || p.Q.Y == null || p.Q.X.Length != 32 || p.Q.Y.Length != 32)
                throw new CryptographicException("Invalid P-256 public key parameters.");
            var x = new BigInteger(p.Q.X, isUnsigned: true, isBigEndian: true);
            var y = new BigInteger(p.Q.Y, isUnsigned: true, isBigEndian: true);
            return new AffinePoint(x, y, false);
        }

        public static byte[] EncodePoint(AffinePoint pt)
        {
            if (pt.IsInfinity || !IsOnCurve(pt))
                throw new CryptographicException("Cannot encode invalid P-256 point.");
            byte[] buf = new byte[PublicKeyBytes];
            buf[0] = 0x04;
            ToFixed32BigEndian(pt.X).CopyTo(buf, 1);
            ToFixed32BigEndian(pt.Y).CopyTo(buf, 33);
            return buf;
        }

        public static AffinePoint DecodePoint(ReadOnlySpan<byte> uncompressed)
        {
            if (uncompressed.Length != PublicKeyBytes || uncompressed[0] != 0x04)
                throw new CryptographicException("Invalid remote P-256 point encoding.");
            var x = new BigInteger(uncompressed.Slice(1, 32), isUnsigned: true, isBigEndian: true);
            var y = new BigInteger(uncompressed.Slice(33, 32), isUnsigned: true, isBigEndian: true);
            var pt = new AffinePoint(x, y, false);
            if (!IsOnCurve(pt))
                throw new CryptographicException("Remote P-256 point is not on curve.");
            return pt;
        }

        public static byte[] DeriveNativeEcdhSecret(ECDiffieHellman local, AffinePoint remotePoint)
        {
            if (!IsOnCurve(remotePoint))
                throw new CryptographicException("Invalid remote P-256 public key.");
            var remoteParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = ToFixed32BigEndian(remotePoint.X),
                    Y = ToFixed32BigEndian(remotePoint.Y)
                }
            };
            using var remote = ECDiffieHellman.Create(remoteParams);
            return local.DeriveRawSecretAgreement(remote.PublicKey);
        }

        private static byte[] ToFixed32BigEndian(BigInteger value)
        {
            byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
            if (raw.Length == 32)
                return raw;
            if (raw.Length > 32)
                throw new CryptographicException("Coordinate exceeds 256 bits.");
            byte[] padded = new byte[32];
            raw.CopyTo(padded, 32 - raw.Length);
            return padded;
        }
    }

    internal static async Task<bool> ReadExactOrEofAsync(Stream stream, Memory<byte> destination, CancellationToken ct)
    {
        int readTotal = 0;
        while (readTotal < destination.Length)
        {
            int n = await stream.ReadAsync(destination[readTotal..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (readTotal == 0)
                    return false;
                throw new EndOfStreamException("Unexpected end of encrypted stream.");
            }
            readTotal += n;
        }
        return true;
    }
}

/// <summary>
/// Tracks failed authentication attempts per remote IP to block internet brute-force scanners
/// before they can repeatedly probe the room password.
/// </summary>
public sealed class AuthRateLimiter
{
    private sealed class Entry
    {
        public int Failures;
        public long WindowStartMs;
        public long BlockedUntilMs;
    }

    private const int MaxEntries = 4096;
    private readonly int _maxFailures;
    private readonly long _windowMs;
    private readonly long _blockDurationMs;
    private readonly bool _ignoreLoopback;
    private readonly Func<long> _clockMs;
    private readonly ConcurrentDictionary<IPAddress, Entry> _entries = new();

    public AuthRateLimiter(
        int maxFailures = 5,
        int windowSeconds = 60,
        int blockSeconds = 60,
        bool ignoreLoopback = true,
        Func<long>? clockMs = null)
    {
        _maxFailures = Math.Max(1, maxFailures);
        _windowMs = Math.Max(1, windowSeconds) * 1000L;
        _blockDurationMs = Math.Max(1, blockSeconds) * 1000L;
        _ignoreLoopback = ignoreLoopback;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public bool IsBlocked(IPAddress? address)
    {
        if (address == null || (_ignoreLoopback && IPAddress.IsLoopback(address)))
            return false;

        if (!_entries.TryGetValue(address, out var entry))
            return false;

        long now = _clockMs();
        lock (entry)
            return now < entry.BlockedUntilMs;
    }

    public void RecordFailure(IPAddress? address)
    {
        if (address == null || (_ignoreLoopback && IPAddress.IsLoopback(address)))
            return;

        long now = _clockMs();
        if (_entries.Count >= MaxEntries)
            Prune(now);

        var entry = _entries.GetOrAdd(address, _ => new Entry { WindowStartMs = now });
        lock (entry)
        {
            if (now - entry.WindowStartMs > _windowMs)
            {
                entry.WindowStartMs = now;
                entry.Failures = 0;
            }

            entry.Failures++;
            if (entry.Failures >= _maxFailures)
            {
                entry.BlockedUntilMs = now + _blockDurationMs;
                entry.Failures = 0;
                entry.WindowStartMs = now;
            }
        }
    }

    public void RecordSuccess(IPAddress? address)
    {
        if (address != null)
            _entries.TryRemove(address, out _);
    }

    private void Prune(long now)
    {
        foreach (var kvp in _entries)
        {
            bool expired;
            lock (kvp.Value)
                expired = now >= kvp.Value.BlockedUntilMs && now - kvp.Value.WindowStartMs > _windowMs;
            if (expired)
                _entries.TryRemove(kvp.Key, out _);
        }
    }
}

/// <summary>
/// Full-duplex AES-256-GCM record stream over TCP.
/// Wire format per record: [CipherLen (4B LE, 1..65536)] [Tag (16B)] [Ciphertext (CipherLen bytes)].
/// Uses monotonic 64-bit counter nonces with separate directional keys (zero nonce reuse, tamper/replay proof).
/// </summary>
public sealed class EncryptedRecordStream : Stream
{
    public const int MaxRecordPlaintextBytes = 64 * 1024;
    private const int TagBytes = 16;
    private const int RecordHeaderBytes = 4 + TagBytes; // 20

    private readonly Stream _inner;
    private readonly AesGcm _writeGcm;
    private readonly AesGcm _readGcm;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private ulong _writeCounter;
    private ulong _readCounter;
    private byte[] _readPlainBuf = [];
    private int _readPlainOffset;
    private int _readPlainCount;
    private bool _disposed;

    public EncryptedRecordStream(Stream inner, byte[] writeKey, byte[] readKey)
    {
        _inner = inner;
        _writeGcm = new AesGcm(writeKey, TagBytes);
        _readGcm = new AesGcm(readKey, TagBytes);
        CryptographicOperations.ZeroMemory(writeKey);
        CryptographicOperations.ZeroMemory(readKey);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int chunkLen = Math.Min(MaxRecordPlaintextBytes, buffer.Length - offset);
                int wireLen = RecordHeaderBytes + chunkLen;
                byte[] rented = ArrayPool<byte>.Shared.Rent(wireLen);
                try
                {
                    EncryptRecord(buffer.Span.Slice(offset, chunkLen), rented.AsSpan(0, wireLen));
                    await _inner.WriteAsync(rented.AsMemory(0, wireLen), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
                offset += chunkLen;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;

        if (_readPlainCount > 0)
            return CopyFromReadBuffer(buffer.Span);

        byte[] header = new byte[RecordHeaderBytes];
        if (!await SecureTransport.ReadExactOrEofAsync(_inner, header, cancellationToken).ConfigureAwait(false))
            return 0;

        int cipherLen = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (cipherLen <= 0 || cipherLen > MaxRecordPlaintextBytes)
            throw new InvalidDataException($"Invalid encrypted record length: {cipherLen}.");

        byte[] rentedCipher = ArrayPool<byte>.Shared.Rent(cipherLen);
        try
        {
            if (!await SecureTransport.ReadExactOrEofAsync(_inner, rentedCipher.AsMemory(0, cipherLen), cancellationToken).ConfigureAwait(false))
                throw new EndOfStreamException("Truncated encrypted record.");

            if (_readPlainBuf.Length < cipherLen)
                _readPlainBuf = new byte[cipherLen];

            DecryptRecord(header, rentedCipher.AsSpan(0, cipherLen), _readPlainBuf.AsSpan(0, cipherLen));
            _readPlainOffset = 0;
            _readPlainCount = cipherLen;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedCipher);
        }

        return CopyFromReadBuffer(buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
    public override void Flush() => _inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private int CopyFromReadBuffer(Span<byte> destination)
    {
        int toCopy = Math.Min(destination.Length, _readPlainCount);
        _readPlainBuf.AsSpan(_readPlainOffset, toCopy).CopyTo(destination);
        _readPlainOffset += toCopy;
        _readPlainCount -= toCopy;
        return toCopy;
    }

    private void EncryptRecord(ReadOnlySpan<byte> plaintext, Span<byte> wireOut)
    {
        ulong seq = _writeCounter++;
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);

        Span<byte> aad = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(aad, plaintext.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(aad[4..], seq);

        BinaryPrimitives.WriteInt32LittleEndian(wireOut, plaintext.Length);
        var tag = wireOut.Slice(4, TagBytes);
        var ciphertext = wireOut.Slice(RecordHeaderBytes, plaintext.Length);
        _writeGcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
    }

    private void DecryptRecord(ReadOnlySpan<byte> header, ReadOnlySpan<byte> ciphertext, Span<byte> plaintextOut)
    {
        ulong seq = _readCounter++;
        Span<byte> nonce = stackalloc byte[12];
        nonce[..4].Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);

        Span<byte> aad = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(aad, ciphertext.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(aad[4..], seq);

        var tag = header.Slice(4, TagBytes);
        try
        {
            _readGcm.Decrypt(nonce, ciphertext, tag, plaintextOut, aad);
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new InvalidDataException("Encrypted stream integrity check failed.", ex);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _writeGcm.Dispose();
                _readGcm.Dispose();
                _writeLock.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
