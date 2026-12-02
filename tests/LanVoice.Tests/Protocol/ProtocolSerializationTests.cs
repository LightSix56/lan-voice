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

    [Fact]
    public void MediaFrame_SupportsVideoH264AndKeyframes()
    {
        byte[] idrAu = [0x00, 0x00, 0x00, 0x01, 0x65, 0xAA, 0xBB];
        byte[] pAu = [0x00, 0x00, 0x00, 0x01, 0x41, 0x11, 0x22];

        byte[] wrappedIdr = MediaFrame.WrapH264(isKeyframe: true, idrAu);
        byte[] wrappedP = MediaFrame.WrapH264(isKeyframe: false, pAu);

        Assert.True(MediaFrame.TryGetKind(wrappedIdr, out var kindIdr));
        Assert.Equal(MediaFrameKind.VideoH264, kindIdr);
        Assert.True(MediaFrame.IsH264Keyframe(wrappedIdr));

        Assert.True(MediaFrame.TryGetKind(wrappedP, out var kindP));
        Assert.Equal(MediaFrameKind.VideoH264, kindP);
        Assert.False(MediaFrame.IsH264Keyframe(wrappedP));

        Assert.True(MediaFrame.TryUnwrapH264Payload(wrappedIdr.AsSpan(1), out bool isKey, out var au));
        Assert.True(isKey);
        Assert.Equal(idrAu, au.ToArray());
    }

    [Fact]
    public async Task MediaQueue_PreservesH264OrderAndRecoversAtKeyframeWhenCongested()
    {
        var q = new MediaQueue();
        Assert.True(q.Push(MediaFrame.WrapH264(true, [1])));
        Assert.True(q.Push(MediaFrame.WrapH264(false, [2])));
        Assert.True(q.Push(MediaFrame.WrapH264(false, [3])));

        // Push many frames to trigger congestion (>64), then push a fresh keyframe
        for (byte i = 4; i <= 75; i++)
            q.Push(MediaFrame.WrapH264(false, [i]));
        q.Push(MediaFrame.WrapH264(true, [99]));
        q.Push(MediaFrame.WrapH264(false, [100]));
        q.Complete();

        var frames = new List<byte[]>();
        await foreach (var f in q.ReadAllAsync())
            frames.Add(f);

        // Fresh keyframe must survive and not be preceded by broken partial tail after congestion reset
        Assert.Contains(frames, f => MediaFrame.IsH264Keyframe(f) && f[^1] == 99);
        Assert.Equal(100, frames[^1][^1]);
    }

    [Fact]
    public async Task MediaQueue_SupportsFull60FrameH264GopWithoutCongestionDrop()
    {
        var q = new MediaQueue();
        Assert.True(q.Push(MediaFrame.WrapH264(true, [1])));
        for (byte i = 2; i <= 60; i++)
            Assert.True(q.Push(MediaFrame.WrapH264(false, [i])));
        q.Complete();

        var frames = new List<byte[]>();
        await foreach (var f in q.ReadAllAsync())
            frames.Add(f);

        Assert.Equal(60, frames.Count);
        Assert.Equal(1, frames[0][^1]);
        Assert.Equal(60, frames[^1][^1]);
    }
}
