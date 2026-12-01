using System.Buffers.Binary;
using LanVoice.Core.Audio;
using LanVoice.Core.Protocol;

namespace LanVoice.Tests.Protocol;

public class ProtocolSerializationTests
{
    [Fact]
    public async Task ControlFraming_RoundTripsJoinAcceptedWithPeers()
    {
        var original = ControlMessage.CreateJoinAccepted(
            peerId: 2,
            sessionToken: 0xABCDEF12,
            peers:
            [
                new PeerInfo(1, "Host", IsHost: true, IsMuted: false),
                new PeerInfo(2, "Friend", IsHost: false, IsMuted: true)
            ]);

        await using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, original, CancellationToken.None);
        ms.Position = 0;
        var decoded = await ControlFraming.ReadAsync(ms, CancellationToken.None);

        Assert.NotNull(decoded);
        Assert.Equal(ControlMessageType.JoinAccepted, decoded!.Type);
        Assert.Equal((ushort)2, decoded.PeerId);
        Assert.Equal(0xABCDEF12u, decoded.SessionToken);
        Assert.NotNull(decoded.Peers);
        Assert.Equal(2, decoded.Peers!.Count);
        Assert.Equal("Host", decoded.Peers[0].Nickname);
        Assert.True(decoded.Peers[1].IsMuted);
    }

    [Fact]
    public async Task ControlFraming_RejectsOversizedFrameLength()
    {
        await using var ms = new MemoryStream();
        var lenBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBytes, AudioConstants.MaxControlFrameBytes + 1);
        await ms.WriteAsync(lenBytes);
        ms.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ControlFraming.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public async Task ControlFraming_ThrowsInvalidDataExceptionOnMalformedJson()
    {
        byte[] badJson = "{not-valid-json"u8.ToArray();
        await using var ms = new MemoryStream();
        var lenBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBytes, badJson.Length);
        await ms.WriteAsync(lenBytes);
        await ms.WriteAsync(badJson);
        ms.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ControlFraming.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public void VoicePacketCodec_RoundTripsValidPacketAndKeepalive()
    {
        byte[] opus = [1, 2, 3, 4, 5, 6];
        Span<byte> buf = stackalloc byte[AudioConstants.MaxUdpPacketBytes];

        int len = VoicePacketCodec.Write(buf, peerId: 3, sessionToken: 0x11223344u, sequence: 42u, timestampSamples: 40320u, opus);
        Assert.Equal(AudioConstants.VoiceHeaderBytes + opus.Length, len);

        bool ok = VoicePacketCodec.TryParse(buf[..len], out var parsed);
        Assert.True(ok);
        Assert.Equal((ushort)3, parsed.PeerId);
        Assert.Equal(0x11223344u, parsed.SessionToken);
        Assert.Equal(42u, parsed.Sequence);
        Assert.Equal(40320u, parsed.TimestampSamples);
        Assert.Equal(opus, parsed.OpusPayload.ToArray());

        // Empty payload keepalive
        int kaLen = VoicePacketCodec.Write(buf, peerId: 3, sessionToken: 0x11223344u, sequence: 0u, timestampSamples: 0u, ReadOnlySpan<byte>.Empty);
        Assert.True(VoicePacketCodec.TryParse(buf[..kaLen], out var ka));
        Assert.True(ka.IsKeepalive);
    }

    [Fact]
    public void VoicePacketCodec_RejectsBadMagicZeroPeerOrOversize()
    {
        Span<byte> buf = stackalloc byte[32];
        int len = VoicePacketCodec.Write(buf, peerId: 2, sessionToken: 99u, sequence: 1u, timestampSamples: 960u, new byte[] { 7, 8 });

        // Corrupt magic
        buf[0] = 0x00;
        Assert.False(VoicePacketCodec.TryParse(buf[..len], out _));

        // Restore magic, zero peerId
        BinaryPrimitives.WriteUInt16LittleEndian(buf, AudioConstants.VoicePacketMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(buf[2..], 0);
        Assert.False(VoicePacketCodec.TryParse(buf[..len], out _));

        // Too short
        Assert.False(VoicePacketCodec.TryParse(buf[..10], out _));

        // Too large
        byte[] oversized = new byte[AudioConstants.MaxUdpPacketBytes + 1];
        BinaryPrimitives.WriteUInt16LittleEndian(oversized, AudioConstants.VoicePacketMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(oversized.AsSpan(2), 2);
        Assert.False(VoicePacketCodec.TryParse(oversized, out _));
    }
}
