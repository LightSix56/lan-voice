using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;
using LanVoice.Core.Session;

namespace LanVoice.Tests.Protocol;

public class SecureTransportTests
{
    private static (Stream A, Stream B) CreateBidirectionalPipe()
    {
        var aToB = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        var bFromA = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, aToB.ClientSafePipeHandle);
        var bToA = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        var aFromB = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, bToA.ClientSafePipeHandle);
        return (new DuplexPipeStream(aFromB, aToB), new DuplexPipeStream(bFromA, bToA));
    }

    private sealed class DuplexPipeStream(Stream reader, Stream writer) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => writer.Flush();
        public override Task FlushAsync(CancellationToken ct) => writer.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => reader.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => reader.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => writer.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { reader.Dispose(); writer.Dispose(); }
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Handshake_SucceedsWithMatchingPassword_AndEncryptsBidirectionalData()
    {
        var (clientRaw, serverRaw) = CreateBidirectionalPipe();
        using var _c = clientRaw;
        using var _s = serverRaw;

        byte[] salt = SecureTransport.GenerateSalt();
        byte[] psk = SecureTransport.DeriveRoomPsk("secret-room-42", salt);

        var serverTask = SecureTransport.HandshakeServerAsync(serverRaw, salt, psk, IPAddress.Parse("10.0.0.5"), null, default);
        var clientTask = SecureTransport.HandshakeClientAsync(clientRaw, "secret-room-42", default);

        await using var clientSecure = await clientTask;
        await using var serverSecure = await serverTask;
        Assert.NotNull(serverSecure);

        byte[] largePayload = RandomNumberGenerator.GetBytes(150_000); // spans multiple 64KB AES-GCM records
        var writeTask = clientSecure.WriteAsync(largePayload).AsTask();
        byte[] received = new byte[largePayload.Length];
        await serverSecure!.ReadExactlyAsync(received);
        await writeTask;

        Assert.Equal(largePayload, received);

        byte[] reply = Encoding.UTF8.GetBytes("hello encrypted world");
        await serverSecure.WriteAsync(reply);
        byte[] replyRecv = new byte[reply.Length];
        await clientSecure.ReadExactlyAsync(replyRecv);
        Assert.Equal(reply, replyRecv);
    }

    [Fact]
    public async Task Handshake_RejectsWrongPassword_WithAuthenticationException()
    {
        var (clientRaw, serverRaw) = CreateBidirectionalPipe();
        using var _c = clientRaw;
        using var _s = serverRaw;

        byte[] salt = SecureTransport.GenerateSalt();
        byte[] psk = SecureTransport.DeriveRoomPsk("correct-password", salt);
        var limiter = new AuthRateLimiter(maxFailures: 5, ignoreLoopback: false);
        var ip = IPAddress.Parse("203.0.113.10");

        var serverTask = SecureTransport.HandshakeServerAsync(serverRaw, salt, psk, ip, limiter, default);
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            SecureTransport.HandshakeClientAsync(clientRaw, "wrong-password", default));

        clientRaw.Dispose();
        var serverResult = await serverTask;
        Assert.Null(serverResult);
    }

    [Fact]
    public void AuthRateLimiter_BlocksAfterMaxFailures_AndUnblocksAfterWindow()
    {
        long nowMs = 1000;
        var limiter = new AuthRateLimiter(maxFailures: 3, windowSeconds: 60, blockSeconds: 60, ignoreLoopback: false, clockMs: () => nowMs);
        var attacker = IPAddress.Parse("198.51.100.77");

        Assert.False(limiter.IsBlocked(attacker));
        limiter.RecordFailure(attacker);
        limiter.RecordFailure(attacker);
        Assert.False(limiter.IsBlocked(attacker));
        limiter.RecordFailure(attacker);
        Assert.True(limiter.IsBlocked(attacker));

        nowMs += 61_000;
        Assert.False(limiter.IsBlocked(attacker));
    }

    [Fact]
    public void EncryptedVoicePacket_RoundTrips_AndRejectsTamperedOrWrongKey()
    {
        byte[] key = SecureTransport.GenerateVoiceKey();
        byte[] wrongKey = SecureTransport.GenerateVoiceKey();
        using var gcm = new AesGcm(key, AudioConstants.EncryptedVoiceTagBytes);
        using var wrongGcm = new AesGcm(wrongKey, AudioConstants.EncryptedVoiceTagBytes);

        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] datagram = new byte[AudioConstants.EncryptedVoiceOverheadBytes + payload.Length];
        int len = VoicePacketCodec.WriteEncrypted(datagram, gcm, isServerToClient: false, peerId: 3, sessionToken: 0xAABBCCDD, sequence: 42, timestampSamples: 40320, packetNonce: 7, payload);

        Assert.Equal(datagram.Length, len);
        Assert.True(VoicePacketCodec.TryDecrypt(datagram, gcm, isServerToClient: false, out var decoded));
        Assert.Equal((ushort)3, decoded.PeerId);
        Assert.Equal(0xAABBCCDDu, decoded.SessionToken);
        Assert.Equal(42u, decoded.Sequence);
        Assert.Equal(payload, decoded.OpusPayload.ToArray());

        // Wrong direction or wrong key must fail authentication
        Assert.False(VoicePacketCodec.TryDecrypt(datagram, gcm, isServerToClient: true, out _));
        Assert.False(VoicePacketCodec.TryDecrypt(datagram, wrongGcm, isServerToClient: false, out _));

        // Flipping 1 bit in header (AAD) or ciphertext must fail authentication
        byte[] tamperedHeader = datagram.ToArray();
        tamperedHeader[8] ^= 0x01;
        Assert.False(VoicePacketCodec.TryDecrypt(tamperedHeader, gcm, isServerToClient: false, out _));

        byte[] tamperedBody = datagram.ToArray();
        tamperedBody[^1] ^= 0x80;
        Assert.False(VoicePacketCodec.TryDecrypt(tamperedBody, gcm, isServerToClient: false, out _));
    }

    [Fact]
    public async Task PasswordProtectedRoom_BlocksWrongPassword_AndAllowsEncryptedChat()
    {
        await using var server = new RoomServer(IPAddress.Loopback, port: 0, password: "my-secret-pass");
        await server.StartAsync();
        await using var host = new VoiceClient();
        await host.ConnectLocalAsync(server, "Host");

        await using var intruder = new VoiceClient();
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            intruder.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Intruder", "bad-pass"));

        await using var friend = new VoiceClient();
        var gotChat = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        friend.ChatMessageReceived += m => { if (m.Text != null) gotChat.TrySetResult(m.Text); };
        await friend.ConnectRemoteAsync(IPAddress.Loopback, IPAddress.Loopback, server.BoundPort, "Friend", "my-secret-pass");

        await host.SendChatAsync("Секретное сообщение");
        string received = await gotChat.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("Секретное сообщение", received);
    }

    [Fact]
    public void GenerateReadablePassword_HasExpectedFormatAndEntropy()
    {
        string p1 = SecureTransport.GenerateReadablePassword();
        string p2 = SecureTransport.GenerateReadablePassword();
        Assert.Equal(14, p1.Length); // xxxx-xxxx-xxxx
        Assert.Equal('-', p1[4]);
        Assert.Equal('-', p1[9]);
        Assert.NotEqual(p1, p2);
    }

    [Fact]
    public async Task Spake2_ServerChallenge_HasNoServerProofOracle_AndWrongPasswordCountsInRateLimiter()
    {
        // 1. Verify ServerChallenge wire format has no serverProof (1 status + 65 point Y + 16 serverNonce + 16 salt = 98 bytes).
        {
            var (clientRaw, serverRaw) = CreateBidirectionalPipe();
            using var _c = clientRaw;
            using var _s = serverRaw;

            byte[] salt = SecureTransport.GenerateSalt();
            byte[] psk = SecureTransport.DeriveRoomPsk("secret", salt);
            var serverTask = SecureTransport.HandshakeServerAsync(serverRaw, salt, psk, IPAddress.Parse("203.0.113.1"), null, default);

            byte[] clientInit = new byte[4 + 16];
            Encoding.ASCII.GetBytes("LV5\0", clientInit);
            RandomNumberGenerator.Fill(clientInit.AsSpan(4, 16));
            await clientRaw.WriteAsync(clientInit);
            await clientRaw.FlushAsync();

            byte[] challenge = new byte[1 + 65 + 16 + 16];
            await clientRaw.ReadExactlyAsync(challenge);
            Assert.Equal(0x00, challenge[0]); // StatusOk
            Assert.Equal(0x04, challenge[1]); // uncompressed P-256 point Y
            Assert.Equal(salt, challenge.AsSpan(1 + 65 + 16, 16).ToArray());

            // Closing the client now before sending ClientFinish must abort the server cleanly without any serverProof.
            clientRaw.Dispose();
            Assert.Null(await serverTask);
        }

        // 2. Verify wrong password is immediately recorded in AuthRateLimiter.
        {
            var (clientRaw, serverRaw) = CreateBidirectionalPipe();
            using var _c = clientRaw;
            using var _s = serverRaw;

            byte[] salt = SecureTransport.GenerateSalt();
            byte[] psk = SecureTransport.DeriveRoomPsk("real-pass", salt);
            var limiter = new AuthRateLimiter(maxFailures: 1, ignoreLoopback: false);
            var attackerIp = IPAddress.Parse("203.0.113.99");

            Assert.False(limiter.IsBlocked(attackerIp));
            var serverTask = SecureTransport.HandshakeServerAsync(serverRaw, salt, psk, attackerIp, limiter, default);
            await Assert.ThrowsAsync<AuthenticationException>(() =>
                SecureTransport.HandshakeClientAsync(clientRaw, "guessed-pass", default));
            clientRaw.Dispose();
            Assert.Null(await serverTask);
            Assert.True(limiter.IsBlocked(attackerIp));
        }
    }
}
