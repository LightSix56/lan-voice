using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace LanVoice.Core.Protocol;

/// <summary>
/// Authenticated key exchange (ECDH P-256 + PBKDF2-SHA256 room PSK + HKDF-SHA256)
/// and AES-256-GCM encrypted record stream for TCP control, chat, files, and screen-share traffic.
/// </summary>
public static class SecureTransport
{
    public const int KeyBytes = 32;
    public const int SaltBytes = 16;
    public const int NonceBytes = 16;
    public const int ProofBytes = 32;
    public const int PublicKeyBytes = 65; // Uncompressed NIST P-256: 0x04 || X(32) || Y(32)
    public const int Pbkdf2Iterations = 50_000;

    private static readonly byte[] HandshakeMagic = "LV4\0"u8.ToArray();
    private const int ClientHelloBytes = 4 + PublicKeyBytes + NonceBytes; // 85
    private const int ServerHelloBytes = 1 + PublicKeyBytes + NonceBytes + SaltBytes + ProofBytes; // 130

    private const byte StatusOk = 0;
    private const byte StatusBadPassword = 1;
    private const byte StatusRateLimited = 2;

    private static readonly char[] ReadableAlphabet = "abcdefghjkmnpqrstuvwxyz23456789".ToCharArray();

    public static byte[] GenerateSalt() => RandomNumberGenerator.GetBytes(SaltBytes);

    public static byte[] GenerateVoiceKey() => RandomNumberGenerator.GetBytes(KeyBytes);

    /// <summary>Generates a readable 12-character room password (e.g. k7m2-p9x4-q3w8, ~60 bits of entropy).</summary>
    public static string GenerateReadablePassword()
    {
        Span<char> chars = stackalloc char[14];
        Span<byte> rnd = stackalloc byte[12];
        RandomNumberGenerator.Fill(rnd);
        int dst = 0;
        for (int i = 0; i < 12; i++)
        {
            if (i > 0 && i % 4 == 0)
                chars[dst++] = '-';
            chars[dst++] = ReadableAlphabet[rnd[i] % ReadableAlphabet.Length];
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
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] clientPub = ExportUncompressedPublicKey(ecdh);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(NonceBytes);

        byte[] clientHello = new byte[ClientHelloBytes];
        HandshakeMagic.CopyTo(clientHello, 0);
        clientPub.CopyTo(clientHello, 4);
        clientNonce.CopyTo(clientHello, 4 + PublicKeyBytes);

        await rawStream.WriteAsync(clientHello, ct).ConfigureAwait(false);
        await rawStream.FlushAsync(ct).ConfigureAwait(false);

        byte[] statusBuf = new byte[1];
        if (!await ReadExactOrEofAsync(rawStream, statusBuf, ct).ConfigureAwait(false))
            throw new IOException("Хост закрыл соединение при рукопожатии.");

        if (statusBuf[0] == StatusRateLimited)
            throw new AuthenticationException("Слишком много неудачных попыток входа. Подождите минуту.");
        if (statusBuf[0] != StatusOk)
            throw new InvalidDataException("Неподдерживаемый ответ сервера при шифровании.");

        byte[] serverRest = new byte[ServerHelloBytes - 1];
        if (!await ReadExactOrEofAsync(rawStream, serverRest, ct).ConfigureAwait(false))
            throw new IOException("Хост закрыл соединение при рукопожатии.");

        var serverPub = serverRest.AsSpan(0, PublicKeyBytes);
        var serverNonce = serverRest.AsSpan(PublicKeyBytes, NonceBytes);
        var roomSalt = serverRest.AsSpan(PublicKeyBytes + NonceBytes, SaltBytes);
        var serverProof = serverRest.AsSpan(PublicKeyBytes + NonceBytes + SaltBytes, ProofBytes);

        byte[] roomPsk = DeriveRoomPsk(password, roomSalt);
        byte[] sharedSecret = DeriveSharedSecret(ecdh, serverPub);
        var (c2sKey, s2cKey, expectedServerProof, clientProof) = DeriveSessionMaterial(
            clientHello, statusBuf[0], serverPub, serverNonce, roomSalt, clientNonce, sharedSecret, roomPsk);

        CryptographicOperations.ZeroMemory(sharedSecret);
        CryptographicOperations.ZeroMemory(roomPsk);

        if (!CryptographicOperations.FixedTimeEquals(serverProof, expectedServerProof))
        {
            CryptographicOperations.ZeroMemory(c2sKey);
            CryptographicOperations.ZeroMemory(s2cKey);
            throw new AuthenticationException("Неверный пароль комнаты.");
        }

        await rawStream.WriteAsync(clientProof, ct).ConfigureAwait(false);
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

        return new EncryptedRecordStream(rawStream, writeKey: c2sKey, readKey: s2cKey);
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

        byte[] clientHello = new byte[ClientHelloBytes];
        if (!await ReadExactOrEofAsync(rawStream, clientHello, ct).ConfigureAwait(false))
            return null;

        if (!clientHello.AsSpan(0, 4).SequenceEqual(HandshakeMagic))
            return null;

        var clientPub = clientHello.AsSpan(4, PublicKeyBytes);
        var clientNonce = clientHello.AsSpan(4 + PublicKeyBytes, NonceBytes);

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] serverPub = ExportUncompressedPublicKey(ecdh);
        byte[] serverNonce = RandomNumberGenerator.GetBytes(NonceBytes);

        byte[] sharedSecret;
        try
        {
            sharedSecret = DeriveSharedSecret(ecdh, clientPub);
        }
        catch (CryptographicException)
        {
            rateLimiter?.RecordFailure(remoteAddress);
            return null;
        }

        var (c2sKey, s2cKey, serverProof, expectedClientProof) = DeriveSessionMaterial(
            clientHello, StatusOk, serverPub, serverNonce, roomSalt, clientNonce, sharedSecret, roomPsk);

        CryptographicOperations.ZeroMemory(sharedSecret);

        byte[] serverHello = new byte[ServerHelloBytes];
        serverHello[0] = StatusOk;
        serverPub.CopyTo(serverHello, 1);
        serverNonce.CopyTo(serverHello, 1 + PublicKeyBytes);
        roomSalt.CopyTo(serverHello, 1 + PublicKeyBytes + NonceBytes);
        serverProof.CopyTo(serverHello, 1 + PublicKeyBytes + NonceBytes + SaltBytes);

        await rawStream.WriteAsync(serverHello, ct).ConfigureAwait(false);
        await rawStream.FlushAsync(ct).ConfigureAwait(false);

        byte[] clientProof = new byte[ProofBytes];
        if (!await ReadExactOrEofAsync(rawStream, clientProof, ct).ConfigureAwait(false))
        {
            // Client aborted after verifying ServerProof (typically wrong password).
            rateLimiter?.RecordFailure(remoteAddress);
            CryptographicOperations.ZeroMemory(c2sKey);
            CryptographicOperations.ZeroMemory(s2cKey);
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(clientProof, expectedClientProof))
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
        await rawStream.WriteAsync(new[] { StatusOk }, ct).ConfigureAwait(false);
        await rawStream.FlushAsync(ct).ConfigureAwait(false);

        return new EncryptedRecordStream(rawStream, writeKey: s2cKey, readKey: c2sKey);
    }

    private static (byte[] C2SKey, byte[] S2CKey, byte[] ServerProof, byte[] ClientProof) DeriveSessionMaterial(
        ReadOnlySpan<byte> clientHello,
        byte serverStatus,
        ReadOnlySpan<byte> serverPub,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> roomSalt,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> roomPsk)
    {
        Span<byte> transcript = stackalloc byte[ClientHelloBytes + 1 + PublicKeyBytes + NonceBytes + SaltBytes];
        int pos = 0;
        clientHello.CopyTo(transcript[pos..]); pos += clientHello.Length;
        transcript[pos++] = serverStatus;
        serverPub.CopyTo(transcript[pos..]); pos += serverPub.Length;
        serverNonce.CopyTo(transcript[pos..]); pos += serverNonce.Length;
        roomSalt.CopyTo(transcript[pos..]);

        Span<byte> transcriptHash = stackalloc byte[32];
        SHA256.HashData(transcript, transcriptHash);

        Span<byte> ikm = stackalloc byte[sharedSecret.Length + roomPsk.Length];
        sharedSecret.CopyTo(ikm);
        roomPsk.CopyTo(ikm[sharedSecret.Length..]);

        Span<byte> hkdfSalt = stackalloc byte[NonceBytes * 2];
        clientNonce.CopyTo(hkdfSalt);
        serverNonce.CopyTo(hkdfSalt[NonceBytes..]);

        Span<byte> masterKey = stackalloc byte[KeyBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, masterKey, hkdfSalt, "LanVoice-v4-master"u8);

        byte[] c2sKey = new byte[KeyBytes];
        byte[] s2cKey = new byte[KeyBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, c2sKey, hkdfSalt, "LanVoice-v4-c2s"u8);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, s2cKey, hkdfSalt, "LanVoice-v4-s2c"u8);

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

    private static byte[] ExportUncompressedPublicKey(ECDiffieHellman ecdh)
    {
        var p = ecdh.ExportParameters(includePrivateParameters: false);
        if (p.Q.X == null || p.Q.Y == null || p.Q.X.Length != 32 || p.Q.Y.Length != 32)
            throw new CryptographicException("Invalid P-256 public key parameters.");

        byte[] pub = new byte[PublicKeyBytes];
        pub[0] = 0x04;
        p.Q.X.CopyTo(pub, 1);
        p.Q.Y.CopyTo(pub, 33);
        return pub;
    }

    private static byte[] DeriveSharedSecret(ECDiffieHellman local, ReadOnlySpan<byte> remoteUncompressed)
    {
        if (remoteUncompressed.Length != PublicKeyBytes || remoteUncompressed[0] != 0x04)
            throw new CryptographicException("Invalid remote P-256 public key.");

        var remoteParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = remoteUncompressed.Slice(1, 32).ToArray(),
                Y = remoteUncompressed.Slice(33, 32).ToArray()
            }
        };

        using var remote = ECDiffieHellman.Create(remoteParams);
        return local.DeriveRawSecretAgreement(remote.PublicKey);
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
