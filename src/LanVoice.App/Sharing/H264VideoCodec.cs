using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice.MediaFoundation;

namespace LanVoice.App.Sharing;

public readonly record struct EncodedVideoPacket(bool IsKeyframe, byte[] Data);

internal static class MfRuntime
{
    private static readonly object InitLock = new();
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        lock (InitLock)
        {
            if (_initialized)
                return;
            MediaFactory.MFStartup();
            _initialized = true;
        }
    }

    public static ulong Pack2UInt32(uint high, uint low) => ((ulong)high << 32) | low;

    public static void Unpack2UInt32(ulong packed, out int high, out int low)
    {
        high = (int)(packed >> 32);
        low = (int)(packed & 0xFFFFFFFF);
    }

    public static readonly Guid SubtypeH264 = VideoFormatGuids.FromFourCC(new FourCC("H264"));
    public static readonly Guid SubtypeNv12 = VideoFormatGuids.FromFourCC(new FourCC("NV12"));

    // Standard Media Foundation HRESULT codes
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);

    // CodecAPI property GUIDs (codecapi.h)
    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("bf7a852f-6868-4824-8b35-4e8a52f9e4fc");

    // MF_MT_DEFAULT_STRIDE & MF_MT_MINIMUM_DISPLAY_APERTURE & MF_MT_MPEG2_PROFILE
    public static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");

    private static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public uint uintVal;
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICodecAPI
    {
        [PreserveSig] int IsSupported([In] ref Guid Api);
        [PreserveSig] int IsModifiable([In] ref Guid Api);
        [PreserveSig] int GetParameterRange([In] ref Guid Api, out PropVariant ValueMin, out PropVariant ValueMax, out PropVariant SteppingDelta);
        [PreserveSig] int GetParameterValues([In] ref Guid Api, out IntPtr Values, out uint ValuesCount);
        [PreserveSig] int GetDefaultValue([In] ref Guid Api, out PropVariant Value);
        [PreserveSig] int GetValue([In] ref Guid Api, out PropVariant Value);
        [PreserveSig] int SetValue([In] ref Guid Api, [In] ref PropVariant Value);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeOutputDataBuffer
    {
        public int StreamID;
        public IntPtr Sample;
        public int Status;
        public IntPtr Events;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ProcessOutputDelegate(
        IntPtr thisPtr,
        int dwFlags,
        int cOutputBufferCount,
        ref NativeOutputDataBuffer outputSamples,
        out int pdwStatus);

    public static unsafe int CallProcessOutput(
        IMFTransform transform,
        ProcessOutputFlags flags,
        IMFSample? providedSample,
        out IMFSample? outputSample,
        out int status)
    {
        var buf = new NativeOutputDataBuffer
        {
            StreamID = 0,
            Sample = providedSample?.NativePointer ?? IntPtr.Zero,
            Status = 0,
            Events = IntPtr.Zero
        };

        IntPtr vtable = *(IntPtr*)transform.NativePointer;
        IntPtr fnPtr = *((IntPtr*)vtable + 25); // IMFTransform::ProcessOutput is vtable slot 25
        var fn = Marshal.GetDelegateForFunctionPointer<ProcessOutputDelegate>(fnPtr);
        int hr = fn(transform.NativePointer, (int)flags, 1, ref buf, out status);

        if (buf.Events != IntPtr.Zero)
            Marshal.Release(buf.Events);

        if (providedSample == null && buf.Sample != IntPtr.Zero)
            outputSample = new IMFSample(buf.Sample);
        else
            outputSample = providedSample;

        return hr;
    }

    public static void TrySetCodecBool(IMFTransform transform, Guid api, bool value)
    {
        try
        {
            if (Marshal.QueryInterface(transform.NativePointer, in IID_ICodecAPI, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
            {
                try
                {
                    var codecApi = (ICodecAPI)Marshal.GetObjectForIUnknown(ptr);
                    var v = new PropVariant { vt = 11 /* VT_BOOL */, boolVal = value ? (short)-1 : (short)0 };
                    codecApi.SetValue(ref api, ref v);
                }
                finally { Marshal.Release(ptr); }
            }
        }
        catch { }
    }

    public static void TrySetCodecUInt32(IMFTransform transform, Guid api, uint value)
    {
        try
        {
            if (Marshal.QueryInterface(transform.NativePointer, in IID_ICodecAPI, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
            {
                try
                {
                    var codecApi = (ICodecAPI)Marshal.GetObjectForIUnknown(ptr);
                    var v = new PropVariant { vt = 19 /* VT_UI4 */, uintVal = value };
                    codecApi.SetValue(ref api, ref v);
                }
                finally { Marshal.Release(ptr); }
            }
        }
        catch { }
    }

    public static List<IMFActivate> EnumerateTransforms(Guid category, EnumFlag flags, RegisterTypeInfo? input, RegisterTypeInfo? output)
    {
        MediaFactory.MFTEnumEx(category, (uint)flags, input, output, out IntPtr ptrs, out uint count);
        var list = new List<IMFActivate>((int)count);
        if (ptrs == IntPtr.Zero)
            return list;

        try
        {
            for (int i = 0; i < count; i++)
            {
                IntPtr p = Marshal.ReadIntPtr(ptrs, i * IntPtr.Size);
                if (p != IntPtr.Zero)
                    list.Add(new IMFActivate(p));
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptrs);
        }
        return list;
    }

    public static bool IsAnnexBKeyframe(ReadOnlySpan<byte> annexB)
    {
        for (int i = 0; i + 4 < annexB.Length; i++)
        {
            if (annexB[i] == 0 && annexB[i + 1] == 0)
            {
                int nalOffset = -1;
                if (annexB[i + 2] == 1)
                    nalOffset = i + 3;
                else if (i + 4 < annexB.Length && annexB[i + 2] == 0 && annexB[i + 3] == 1)
                    nalOffset = i + 4;

                if (nalOffset >= 0 && nalOffset < annexB.Length)
                {
                    int nalType = annexB[nalOffset] & 0x1F;
                    if (nalType == 5) // IDR slice
                        return true;
                }
            }
        }
        return false;
    }
}

/// <summary>
/// GPU D3D11 VideoProcessor pipeline: scales BGRA (texture or CPU buffer) to target size and converts to NV12 on GPU.
/// </summary>
internal sealed class D3D11VideoConverter : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IMFDXGIDeviceManager? DeviceManager { get; }

    private readonly ID3D11VideoDevice? _videoDevice;
    private readonly ID3D11VideoContext? _videoContext;
    private readonly bool _ownsDevice;
    private readonly int _dstWidth;
    private readonly int _dstHeight;
    private readonly int _fps;

    private ID3D11Texture2D? _bgraUpload;
    private int _srcWidth;
    private int _srcHeight;

    private const int Nv12RingSize = 3;
    private readonly List<ID3D11Texture2D> _nv12Ring = new(Nv12RingSize);
    private readonly List<ID3D11VideoProcessorOutputView> _vpOutViews = new(Nv12RingSize);
    private int _nv12RingCursor;
    private ID3D11Texture2D? _lastRenderedNv12;
    private ID3D11Texture2D? _nv12Staging;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _vp;
    private ID3D11Texture2D? _lastSourceTexture;
    private bool _usesUploadCopy;
    private ID3D11VideoProcessorInputView? _vpInView;

    public D3D11VideoConverter(int dstWidth, int dstHeight, int fps, ID3D11Device? existingDevice = null)
    {
        _dstWidth = dstWidth;
        _dstHeight = dstHeight;
        _fps = Math.Max(1, fps);
        _ownsDevice = existingDevice == null;

        if (existingDevice != null)
        {
            Device = existingDevice;
            Context = existingDevice.ImmediateContext;
        }
        else
        {
            FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
            var flags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
            if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, flags, levels, out var dev, out _, out var ctx).Failure)
            {
                D3D11.D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out dev, out _, out ctx).CheckError();
            }
            Device = dev!;
            Context = ctx!;
        }

        using (var mt = Device.QueryInterfaceOrNull<ID3D11Multithread>())
            mt?.SetMultithreadProtected(true);

        _videoDevice = Device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        _videoContext = Context.QueryInterfaceOrNull<ID3D11VideoContext>();

        try
        {
            var manager = MediaFactory.MFCreateDXGIDeviceManager();
            manager.ResetDevice(Device);
            DeviceManager = manager;
        }
        catch { }
    }

    public ID3D11Texture2D ConvertFromCpuBgra(byte[] bgra, int srcWidth, int srcHeight, int srcStride)
    {
        EnsureUploadTexture(srcWidth, srcHeight);
        GCHandle pin = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        try
        {
            Context.UpdateSubresource(_bgraUpload!, 0u, null, pin.AddrOfPinnedObject(), (uint)srcStride, 0u);
        }
        finally
        {
            pin.Free();
        }
        return ConvertFromTexture(_bgraUpload!, srcWidth, srcHeight);
    }

    public ID3D11Texture2D ConvertFromTexture(ID3D11Texture2D bgraTexture, int srcWidth, int srcHeight)
    {
        if (_videoDevice == null || _videoContext == null)
            throw new NotSupportedException("ID3D11VideoDevice is unavailable on this adapter.");

        EnsureVideoProcessor(srcWidth, srcHeight);
        if (!ReferenceEquals(_lastSourceTexture, bgraTexture))
        {
            _vpInView?.Dispose();
            _vpInView = null;
            var inDesc = new VideoProcessorInputViewDescription
            {
                FourCC = 0,
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
            };
            if (_videoDevice.CreateVideoProcessorInputView(bgraTexture, _vpEnum!, inDesc, out _vpInView).Failure)
            {
                // Some DXGI duplication textures lack video-processor-compatible BindFlags: GPU-copy into _bgraUpload.
                EnsureUploadTexture(srcWidth, srcHeight);
                Context.CopyResource(_bgraUpload!, bgraTexture);
                _videoDevice.CreateVideoProcessorInputView(_bgraUpload!, _vpEnum!, inDesc, out _vpInView).CheckError();
                _usesUploadCopy = true;
            }
            else
            {
                _usesUploadCopy = false;
            }
            _lastSourceTexture = bgraTexture;
        }
        else if (_usesUploadCopy && !ReferenceEquals(bgraTexture, _bgraUpload))
        {
            Context.CopyResource(_bgraUpload!, bgraTexture);
        }

        var srcRect = new RawRect(0, 0, srcWidth, srcHeight);
        var dstRect = new RawRect(0, 0, _dstWidth, _dstHeight);
        _videoContext.VideoProcessorSetStreamSourceRect(_vp!, 0, true, srcRect);
        _videoContext.VideoProcessorSetStreamDestRect(_vp!, 0, true, dstRect);
        _videoContext.VideoProcessorSetOutputTargetRect(_vp!, true, dstRect);

        var stream = new VideoProcessorStream
        {
            Enable = true,
            OutputIndex = 0,
            InputFrameOrField = 0,
            InputSurface = _vpInView!
        };

        int slot = _nv12RingCursor;
        _nv12RingCursor = (_nv12RingCursor + 1) % _nv12Ring.Count;
        var outTex = _nv12Ring[slot];
        var outView = _vpOutViews[slot];

        _videoContext.VideoProcessorBlt(_vp!, outView, 0, 1, [stream]);
        Context.Flush();
        _lastRenderedNv12 = outTex;
        return outTex;
    }

    public void ReadNv12ToCpuBuffer(byte[] nv12Dest)
    {
        if (_lastRenderedNv12 == null)
            return;

        _nv12Staging ??= Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_dstWidth,
            Height = (uint)_dstHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read
        });

        Context.CopyResource(_nv12Staging, _lastRenderedNv12);
        var mapped = Context.Map(_nv12Staging, 0, MapMode.Read);
        try
        {
            int pitch = (int)mapped.RowPitch;
            int yPlaneBytes = _dstWidth;
            for (int y = 0; y < _dstHeight; y++)
            {
                Marshal.Copy(mapped.DataPointer + y * pitch, nv12Dest, y * yPlaneBytes, yPlaneBytes);
            }
            int uvOffset = _dstWidth * _dstHeight;
            int uvStartRow = _dstHeight;
            int uvRows = _dstHeight / 2;
            for (int y = 0; y < uvRows; y++)
            {
                Marshal.Copy(mapped.DataPointer + (uvStartRow + y) * pitch, nv12Dest, uvOffset + y * yPlaneBytes, yPlaneBytes);
            }
        }
        finally
        {
            Context.Unmap(_nv12Staging, 0);
        }
    }

    private void EnsureUploadTexture(int width, int height)
    {
        if (_bgraUpload != null && _srcWidth == width && _srcHeight == height)
            return;
        if (_usesUploadCopy)
        {
            _vpInView?.Dispose();
            _vpInView = null;
            _lastSourceTexture = null;
            _usesUploadCopy = false;
        }
        _bgraUpload?.Dispose();
        _bgraUpload = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.None
        });
    }

    private void EnsureVideoProcessor(int srcWidth, int srcHeight)
    {
        if (_vp != null && _srcWidth == srcWidth && _srcHeight == srcHeight)
            return;

        _vpInView?.Dispose();
        _vpInView = null;
        _lastSourceTexture = null;
        _usesUploadCopy = false;
        foreach (var v in _vpOutViews) v.Dispose();
        _vpOutViews.Clear();
        _vp?.Dispose();
        _vpEnum?.Dispose();

        _srcWidth = srcWidth;
        _srcHeight = srcHeight;

        if (_nv12Ring.Count == 0)
        {
            for (int i = 0; i < Nv12RingSize; i++)
            {
                ID3D11Texture2D tex;
                try
                {
                    tex = Device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)_dstWidth,
                        Height = (uint)_dstHeight,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.NV12,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
                    });
                }
                catch
                {
                    tex = Device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)_dstWidth,
                        Height = (uint)_dstHeight,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.NV12,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.RenderTarget
                    });
                }
                _nv12Ring.Add(tex);
            }
        }

        var contentDesc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational((uint)_fps, 1u),
            InputWidth = (uint)srcWidth,
            InputHeight = (uint)srcHeight,
            OutputFrameRate = new Rational((uint)_fps, 1u),
            OutputWidth = (uint)_dstWidth,
            OutputHeight = (uint)_dstHeight,
            Usage = VideoUsage.PlaybackNormal
        };

        _videoDevice!.CreateVideoProcessorEnumerator(ref contentDesc, out _vpEnum).CheckError();
        _videoDevice.CreateVideoProcessor(_vpEnum, 0, out _vp).CheckError();

        var outDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
        };
        foreach (var tex in _nv12Ring)
        {
            _videoDevice.CreateVideoProcessorOutputView(tex, _vpEnum, outDesc, out var view).CheckError();
            _vpOutViews.Add(view);
        }
    }

    public void Dispose()
    {
        _vpInView?.Dispose();
        foreach (var v in _vpOutViews) v.Dispose();
        _vpOutViews.Clear();
        _vp?.Dispose();
        _vpEnum?.Dispose();
        _nv12Staging?.Dispose();
        foreach (var t in _nv12Ring) t.Dispose();
        _nv12Ring.Clear();
        _lastRenderedNv12 = null;
        _bgraUpload?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        DeviceManager?.Dispose();
        if (_ownsDevice)
        {
            Context.Dispose();
            Device.Dispose();
        }
    }
}

/// <summary>
/// Hardware-accelerated H.264 encoder (Windows Media Foundation NVENC/AMF/QSV MFT, with software MFT fallback)
/// paired with D3D11 GPU scaling and BGRA->NV12 conversion.
/// </summary>
public sealed class H264VideoEncoder : IDisposable
{
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly long _frameDuration100Ns;
    private readonly D3D11VideoConverter _converter;
    private readonly byte[] _cpuNv12;

    private IMFTransform _encoder = null!;
    private IMFMediaEventGenerator? _events;
    private bool _isAsync;
    private int _pendingInputRequests;
    private bool _useD3D11Input;
    private long _frameIndex;
    private bool _disposed;

    public H264VideoEncoder(int width, int height, int fps, int bitrateBps, object? existingD3DDevice = null)
    {
        MfRuntime.EnsureInitialized();
        _width = Math.Max(16, width & ~1);
        _height = Math.Max(16, height & ~1);
        _fps = Math.Clamp(fps, 1, 120);
        _frameDuration100Ns = 10_000_000L / _fps;

        var d3dDev = existingD3DDevice as ID3D11Device;
        _converter = new D3D11VideoConverter(_width, _height, _fps, d3dDev);
        _cpuNv12 = new byte[_width * _height * 3 / 2];

        try
        {
            InitializeEncoder(bitrateBps);
        }
        catch
        {
            _converter.Dispose();
            throw;
        }
    }

    public int Width => _width;
    public int Height => _height;
    public bool IsHardware { get; private set; }

    private void InitializeEncoder(int bitrateBps)
    {
        var inputInfo = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = MfRuntime.SubtypeNv12 };
        var outputInfo = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = MfRuntime.SubtypeH264 };

        // 1. Prefer hardware MFTs (NVENC / AMF / QuickSync), then fall back to software H.264 MFT.
        var candidates = new List<(IMFActivate Activate, bool Hw)>();
        foreach (var a in MfRuntime.EnumerateTransforms(TransformCategoryGuids.VideoEncoder,
                     EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagAsyncmft | EnumFlag.EnumFlagSortandfilter,
                     inputInfo, outputInfo))
            candidates.Add((a, true));

        foreach (var a in MfRuntime.EnumerateTransforms(TransformCategoryGuids.VideoEncoder,
                     EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagSortandfilter,
                     inputInfo, outputInfo))
            candidates.Add((a, false));

        Exception? lastErr = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var (act, isHw) = candidates[i];
            IMFTransform? mft = null;
            try
            {
                mft = act.ActivateObject<IMFTransform>();
                ConfigureMft(mft, bitrateBps, isHw);
                _encoder = mft;
                IsHardware = isHw;
                for (int j = i + 1; j < candidates.Count; j++)
                    candidates[j].Activate.Dispose();
                act.Dispose();
                return;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                _events?.Dispose();
                _events = null;
                _isAsync = false;
                mft?.Dispose();
                try { act.ShutdownObject(); } catch { }
                act.Dispose();
            }
        }

        throw new NotSupportedException($"Не удалось инициализировать H.264 энкодер Media Foundation: {lastErr?.Message}", lastErr);
    }

    private void ConfigureMft(IMFTransform mft, int bitrateBps, bool isHw)
    {
        _isAsync = false;
        _events = null;
        _pendingInputRequests = 0;
        using var attrs = mft.Attributes;
        bool isAsync = attrs != null &&
                       attrs.GetUInt32(TransformAttributeKeys.TransformAsync, out uint asyncVal).Success &&
                       asyncVal != 0;
        if (isAsync)
        {
            attrs!.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
            _events = mft.QueryInterface<IMFMediaEventGenerator>();
        }
        _isAsync = isAsync;

        bool d3dAware = attrs != null &&
                        ((attrs.GetUInt32(TransformAttributeKeys.D3D11Aware, out uint d3d11Val).Success && d3d11Val != 0) ||
                         (attrs.GetUInt32(TransformAttributeKeys.D3DAware, out uint d3dVal).Success && d3dVal != 0));
        _useD3D11Input = false;
        if (isHw && d3dAware && _converter.DeviceManager != null)
        {
            try
            {
                mft.ProcessMessage(TMessageType.MessageSetD3DManager, (nuint)_converter.DeviceManager.NativePointer);
                _useD3D11Input = true;
            }
            catch { }
        }

        // Low-latency settings before media types
        MfRuntime.TrySetCodecBool(mft, MfRuntime.CODECAPI_AVLowLatencyMode, true);
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncCommonRateControlMode, 3); // LowDelayVBR
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncCommonMeanBitRate, (uint)bitrateBps);
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncMPVGOPSize, (uint)(_fps * 2));
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncMPVDefaultBPictureCount, 0);

        using var outType = MediaFactory.MFCreateMediaType();
        outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        outType.Set(MediaTypeAttributeKeys.Subtype, MfRuntime.SubtypeH264);
        outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrateBps);
        outType.Set(MediaTypeAttributeKeys.FrameSize, MfRuntime.Pack2UInt32((uint)_width, (uint)_height));
        outType.Set(MediaTypeAttributeKeys.FrameRate, MfRuntime.Pack2UInt32((uint)_fps, 1u));
        outType.Set(MediaTypeAttributeKeys.PixelAspectRatio, MfRuntime.Pack2UInt32(1u, 1u));
        outType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        outType.Set(MfRuntime.MF_MT_MPEG2_PROFILE, 77u); // Main Profile

        try
        {
            mft.SetOutputType(0, outType, 0);
        }
        catch (SharpGenException)
        {
            // Retry without explicit profile if driver prefers default
            outType.DeleteItem(MfRuntime.MF_MT_MPEG2_PROFILE);
            mft.SetOutputType(0, outType, 0);
        }

        using var inType = MediaFactory.MFCreateMediaType();
        inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
        inType.Set(MediaTypeAttributeKeys.Subtype, MfRuntime.SubtypeNv12);
        inType.Set(MediaTypeAttributeKeys.FrameSize, MfRuntime.Pack2UInt32((uint)_width, (uint)_height));
        inType.Set(MediaTypeAttributeKeys.FrameRate, MfRuntime.Pack2UInt32((uint)_fps, 1u));
        inType.Set(MediaTypeAttributeKeys.PixelAspectRatio, MfRuntime.Pack2UInt32(1u, 1u));
        inType.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
        mft.SetInputType(0, inType, 0);

        // Re-apply bitrate/GOP after SetOutputType for MFTs that reset CodecAPI on type negotiation
        MfRuntime.TrySetCodecBool(mft, MfRuntime.CODECAPI_AVLowLatencyMode, true);
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncCommonMeanBitRate, (uint)bitrateBps);
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncMPVGOPSize, (uint)(_fps * 2));
        MfRuntime.TrySetCodecUInt32(mft, MfRuntime.CODECAPI_AVEncMPVDefaultBPictureCount, 0);

        mft.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
    }

    public List<EncodedVideoPacket> EncodeBgra(byte[] bgra, int srcWidth, int srcHeight, int srcStride, bool forceKeyframe = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var nv12Tex = _converter.ConvertFromCpuBgra(bgra, srcWidth, srcHeight, srcStride);
        return EncodeNv12Texture(nv12Tex, forceKeyframe);
    }

    internal List<EncodedVideoPacket> EncodeTexture(ID3D11Texture2D bgraTexture, int srcWidth, int srcHeight, bool forceKeyframe = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var nv12Tex = _converter.ConvertFromTexture(bgraTexture, srcWidth, srcHeight);
        return EncodeNv12Texture(nv12Tex, forceKeyframe);
    }

    private List<EncodedVideoPacket> EncodeNv12Texture(ID3D11Texture2D nv12Tex, bool forceKeyframe)
    {
        var packets = new List<EncodedVideoPacket>(1);
        if (forceKeyframe)
            MfRuntime.TrySetCodecUInt32(_encoder, MfRuntime.CODECAPI_AVEncVideoForceKeyFrame, 1);

        using var sample = CreateInputSample(nv12Tex);
        long pts = _frameIndex++ * _frameDuration100Ns;
        sample.SampleTime = pts;
        sample.SampleDuration = _frameDuration100Ns;

        if (_isAsync)
            EncodeAsyncMft(sample, packets);
        else
            EncodeSyncMft(sample, packets);

        return packets;
    }

    private IMFSample CreateInputSample(ID3D11Texture2D nv12Tex)
    {
        var sample = MediaFactory.MFCreateSample();
        if (_useD3D11Input)
        {
            using var buf = MediaFactory.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, nv12Tex, 0, false);
            using var buf2d = buf.QueryInterfaceOrNull<IMF2DBuffer>();
            if (buf2d != null)
            {
                try { buf.CurrentLength = buf2d.ContiguousLength; }
                catch { /* GPU-only DXGI surface without contiguous 1D length query support */ }
            }
            sample.AddBuffer(buf);
            return sample;
        }

        _converter.ReadNv12ToCpuBuffer(_cpuNv12);
        using var memBuf = MediaFactory.MFCreateMemoryBuffer(_cpuNv12.Length);
        memBuf.Lock(out IntPtr ptr, out _, out _);
        try
        {
            Marshal.Copy(_cpuNv12, 0, ptr, _cpuNv12.Length);
        }
        finally
        {
            memBuf.Unlock();
        }
        memBuf.CurrentLength = _cpuNv12.Length;
        sample.AddBuffer(memBuf);
        return sample;
    }

    private void EncodeSyncMft(IMFSample sample, List<EncodedVideoPacket> packets)
    {
        try
        {
            _encoder.ProcessInput(0, sample, 0);
        }
        catch (SharpGenException ex) when (ex.ResultCode.Code == MfRuntime.MF_E_NOTACCEPTING)
        {
            DrainSyncOutputs(packets);
            _encoder.ProcessInput(0, sample, 0);
        }

        DrainSyncOutputs(packets);
    }

    private void DrainSyncOutputs(List<EncodedVideoPacket> packets)
    {
        var outStreamInfo = _encoder.GetOutputStreamInfo(0);
        bool mftProvidesSamples = (outStreamInfo.Flags & 0x100 /* MFT_OUTPUT_STREAM_PROVIDES_SAMPLES */) != 0 ||
                                  (outStreamInfo.Flags & 0x200 /* MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES */) != 0;

        while (true)
        {
            var outBuf = new OutputDataBuffer { StreamID = 0 };
            IMFSample? allocSample = null;
            IMFMediaBuffer? allocBuf = null;
            if (!mftProvidesSamples)
            {
                allocSample = MediaFactory.MFCreateSample();
                allocBuf = MediaFactory.MFCreateMemoryBuffer(Math.Max(256 * 1024, outStreamInfo.Size));
                allocSample.AddBuffer(allocBuf);
                outBuf.Sample = allocSample;
            }

            try
            {
                int hr = MfRuntime.CallProcessOutput(_encoder, ProcessOutputFlags.None, allocSample, out var outSample, out _);
                if (hr == MfRuntime.MF_E_TRANSFORM_NEED_MORE_INPUT)
                    break;
                if (hr == MfRuntime.MF_E_TRANSFORM_STREAM_CHANGE)
                    continue;
                if (hr < 0)
                    Marshal.ThrowExceptionForHR(hr);

                if (outSample != null)
                {
                    ExtractPacket(outSample, packets);
                    if (mftProvidesSamples)
                        outSample.Dispose();
                }
            }
            finally
            {
                allocBuf?.Dispose();
                allocSample?.Dispose();
            }
        }
    }

    private void EncodeAsyncMft(IMFSample sample, List<EncodedVideoPacket> packets)
    {
        const int MF_EVENT_FLAG_NO_WAIT = 1;

        // First drain any already-queued events without blocking.
        DrainAsyncEvents(MF_EVENT_FLAG_NO_WAIT, packets);

        // Wait until the MFT requests an input sample (handling any outputs that arrive meanwhile).
        var waitDeadline = Environment.TickCount64 + 2000;
        while (_pendingInputRequests == 0)
        {
            if (ProcessOneAsyncEvent(MF_EVENT_FLAG_NO_WAIT, packets))
                continue;
            if (Environment.TickCount64 >= waitDeadline)
                throw new TimeoutException("Async MFT did not emit METransformNeedInput within 2000ms.");
            Thread.Sleep(1);
        }

        if (_pendingInputRequests > 0)
        {
            _encoder.ProcessInput(0, sample, 0);
            _pendingInputRequests--;
        }

        // Wait for either the encoded output OR the next NeedInput (e.g., 1-frame pipeline warmup),
        // preserving every NeedInput token in _pendingInputRequests.
        var outDeadline = Environment.TickCount64 + 2000;
        while (packets.Count == 0 && _pendingInputRequests == 0)
        {
            if (ProcessOneAsyncEvent(MF_EVENT_FLAG_NO_WAIT, packets))
                continue;
            if (Environment.TickCount64 >= outDeadline)
                throw new TimeoutException("Async MFT did not emit METransformHaveOutput/NeedInput within 2000ms.");
            Thread.Sleep(1);
        }

        // Harvest any remaining immediate outputs or NeedInput tokens without blocking.
        DrainAsyncEvents(MF_EVENT_FLAG_NO_WAIT, packets);
    }

    private void DrainAsyncEvents(int flags, List<EncodedVideoPacket> packets)
    {
        while (ProcessOneAsyncEvent(flags, packets)) { }
    }

    private bool ProcessOneAsyncEvent(int flags, List<EncodedVideoPacket> packets)
    {
        IMFMediaEvent ev;
        try
        {
            ev = _events!.GetEvent(flags);
        }
        catch (SharpGenException ex) when (ex.ResultCode.Code == MfRuntime.MF_E_NO_EVENTS_AVAILABLE)
        {
            return false;
        }

        using (ev)
        {
            var type = ev.EventType;
            if (type == MediaEventTypes.TransformNeedInput)
            {
                _pendingInputRequests++;
            }
            else if (type == MediaEventTypes.TransformHaveOutput)
            {
                PullOneAsyncOutput(packets);
            }
        }
        return true;
    }

    private void PullOneAsyncOutput(List<EncodedVideoPacket> packets)
    {
        var outStreamInfo = _encoder.GetOutputStreamInfo(0);
        bool mftProvidesSamples = (outStreamInfo.Flags & 0x100 /* MFT_OUTPUT_STREAM_PROVIDES_SAMPLES */) != 0 ||
                                  (outStreamInfo.Flags & 0x200 /* MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES */) != 0;

        IMFSample? allocSample = null;
        IMFMediaBuffer? allocBuf = null;
        if (!mftProvidesSamples)
        {
            allocSample = MediaFactory.MFCreateSample();
            allocBuf = MediaFactory.MFCreateMemoryBuffer(Math.Max(256 * 1024, outStreamInfo.Size));
            allocSample.AddBuffer(allocBuf);
        }

        try
        {
            int hr = MfRuntime.CallProcessOutput(_encoder, ProcessOutputFlags.None, allocSample, out var outSample, out _);
            if (hr == MfRuntime.MF_E_TRANSFORM_NEED_MORE_INPUT)
                return;
            if (hr == MfRuntime.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                RenegotiateAsyncOutputType();
                return;
            }
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            if (outSample != null)
            {
                ExtractPacket(outSample, packets);
                if (mftProvidesSamples)
                    outSample.Dispose();
            }
        }
        finally
        {
            allocBuf?.Dispose();
            allocSample?.Dispose();
        }
    }

    private void RenegotiateAsyncOutputType()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType avail;
            try
            {
                avail = _encoder.GetOutputAvailableType(0, i);
            }
            catch (SharpGenException)
            {
                break;
            }

            using (avail)
            {
                if (avail.GetGUID(MediaTypeAttributeKeys.Subtype, out var sub).Success && sub == MfRuntime.SubtypeH264)
                {
                    _encoder.SetOutputType(0, avail, 0);
                    return;
                }
            }
        }
    }

    private static void ExtractPacket(IMFSample sample, List<EncodedVideoPacket> packets)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out IntPtr ptr, out _, out int len);
        byte[] data;
        try
        {
            if (len <= 0)
                return;
            data = new byte[len];
            Marshal.Copy(ptr, data, 0, len);
        }
        finally
        {
            buffer.Unlock();
        }

        bool isKey = (sample.GetUInt32(SampleAttributeKeys.CleanPoint, out uint clean).Success && clean != 0) ||
                     MfRuntime.IsAnnexBKeyframe(data);
        packets.Add(new EncodedVideoPacket(isKey, data));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _encoder?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0); } catch { }
        try { _encoder?.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0); } catch { }
        _events?.Dispose();
        _encoder?.Dispose();
        _converter.Dispose();
    }
}

/// <summary>
/// Media Foundation H.264 decoder (outputs BGRA frames ready for WPF WriteableBitmap).
/// </summary>
public sealed class H264VideoDecoder : IDisposable
{
    private readonly IMFTransform _decoder = null!;
    private int _width;
    private int _height;
    private int _codedHeight;
    private int _offsetX;
    private int _offsetY;
    private int _stride;
    private byte[] _bgra = [];
    private bool _disposed;

    public H264VideoDecoder()
    {
        MfRuntime.EnsureInitialized();
        var inputInfo = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = MfRuntime.SubtypeH264 };
        var outputInfo = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = MfRuntime.SubtypeNv12 };

        var activates = MfRuntime.EnumerateTransforms(
            TransformCategoryGuids.VideoDecoder,
            EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter,
            inputInfo,
            outputInfo);

        if (activates.Count == 0)
            throw new NotSupportedException("Не найден декодер H.264 Media Foundation.");

        IMFTransform? selected = null;
        Exception? lastErr = null;
        for (int i = 0; i < activates.Count; i++)
        {
            var act = activates[i];
            IMFTransform? candidate = null;
            try
            {
                candidate = act.ActivateObject<IMFTransform>();
                using var attrs = candidate.Attributes;
                if (attrs != null &&
                    attrs.GetUInt32(TransformAttributeKeys.TransformAsync, out uint asyncVal).Success &&
                    asyncVal != 0)
                {
                    candidate.Dispose();
                    try { act.ShutdownObject(); } catch { }
                    act.Dispose();
                    continue;
                }

                // Enable low-latency decoding before configuring media types
                MfRuntime.TrySetCodecBool(candidate, MfRuntime.CODECAPI_AVLowLatencyMode, true);
                MfRuntime.TrySetCodecUInt32(candidate, MfRuntime.CODECAPI_AVLowLatencyMode, 1u);
                try { attrs?.Set(MfRuntime.CODECAPI_AVLowLatencyMode, 1u); } catch { }

                using var inType = MediaFactory.MFCreateMediaType();
                inType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                inType.Set(MediaTypeAttributeKeys.Subtype, MfRuntime.SubtypeH264);
                candidate.SetInputType(0, inType, 0);

                _decoder = candidate;
                SelectNv12OutputType();
                candidate.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
                candidate.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
                selected = candidate;

                for (int j = i + 1; j < activates.Count; j++)
                    activates[j].Dispose();
                act.Dispose();
                break;
            }
            catch (Exception ex)
            {
                lastErr = ex;
                candidate?.Dispose();
                try { act.ShutdownObject(); } catch { }
                act.Dispose();
            }
        }

        if (selected == null)
            throw new NotSupportedException($"Не удалось инициализировать синхронный декодер H.264: {lastErr?.Message}", lastErr);
    }

    private long _decFrameIndex;

    private void SelectNv12OutputType()
    {
        for (int i = 0; ; i++)
        {
            IMFMediaType avail;
            try
            {
                avail = _decoder.GetOutputAvailableType(0, i);
            }
            catch (SharpGenException)
            {
                break;
            }

            using (avail)
            {
                if (avail.GetGUID(MediaTypeAttributeKeys.Subtype, out var sub).Success && sub == MfRuntime.SubtypeNv12)
                {
                    _decoder.SetOutputType(0, avail, 0);
                    using var current = _decoder.GetOutputCurrentType(0);
                    if (current.GetUInt64(MediaTypeAttributeKeys.FrameSize, out ulong packed).Success)
                    {
                        MfRuntime.Unpack2UInt32(packed, out _width, out _codedHeight);
                        _height = _codedHeight;
                    }
                    _offsetX = 0;
                    _offsetY = 0;
                    if (current.GetBlobSize(MediaTypeAttributeKeys.MinimumDisplayAperture, out uint blobSize).Success && blobSize >= 16)
                    {
                        byte[] aperture = current.GetBlob(MediaTypeAttributeKeys.MinimumDisplayAperture);
                        int offX = BitConverter.ToInt16(aperture, 2);
                        int offY = BitConverter.ToInt16(aperture, 6);
                        int visW = BitConverter.ToInt32(aperture, 8);
                        int visH = BitConverter.ToInt32(aperture, 12);
                        if (visW > 0 && visH > 0)
                        {
                            _offsetX = Math.Max(0, offX);
                            _offsetY = Math.Max(0, offY);
                            _width = visW;
                            _height = visH;
                        }
                    }
                    int signedStride = current.GetUInt32(MfRuntime.MF_MT_DEFAULT_STRIDE, out uint s).Success
                        ? unchecked((int)s)
                        : 0;
                    _stride = signedStride > 0 ? signedStride : _width;
                    return;
                }
            }
        }

        throw new NotSupportedException("Декодер H.264 не поддерживает выходной формат NV12.");
    }

    public bool Decode(ReadOnlySpan<byte> annexBAu, out byte[] bgra, out int width, out int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        bgra = [];
        width = 0;
        height = 0;
        if (annexBAu.IsEmpty)
            return false;

        using var sample = MediaFactory.MFCreateSample();
        using var inBuf = MediaFactory.MFCreateMemoryBuffer(annexBAu.Length);
        inBuf.Lock(out IntPtr ptr, out _, out _);
        try
        {
            unsafe
            {
                annexBAu.CopyTo(new Span<byte>((void*)ptr, annexBAu.Length));
            }
        }
        finally
        {
            inBuf.Unlock();
        }
        inBuf.CurrentLength = annexBAu.Length;
        sample.AddBuffer(inBuf);
        sample.SampleTime = _decFrameIndex++ * 333_333L;
        sample.SampleDuration = 333_333L;

        try
        {
            _decoder.ProcessInput(0, sample, 0);
        }
        catch (SharpGenException ex) when (ex.ResultCode.Code == MfRuntime.MF_E_NOTACCEPTING)
        {
            DrainOutput(out bgra, out width, out height);
            _decoder.ProcessInput(0, sample, 0);
        }

        return DrainOutput(out bgra, out width, out height);
    }

    private bool DrainOutput(out byte[] bgra, out int width, out int height)
    {
        bgra = [];
        width = 0;
        height = 0;
        bool gotFrame = false;

        for (int iter = 0; iter < 16; iter++)
        {
            var outInfo = _decoder.GetOutputStreamInfo(0);
            bool provides = (outInfo.Flags & 0x100) != 0 || (outInfo.Flags & 0x200) != 0;
            IMFSample? allocSample = null;
            IMFMediaBuffer? allocMem = null;

            if (!provides)
            {
                int bufSize = Math.Max(outInfo.Size, Math.Max(1, _width * Math.Max(_height, _codedHeight) * 3 / 2));
                allocSample = MediaFactory.MFCreateSample();
                allocMem = MediaFactory.MFCreateMemoryBuffer(bufSize);
                allocSample.AddBuffer(allocMem);
            }

            try
            {
                int hr = MfRuntime.CallProcessOutput(_decoder, ProcessOutputFlags.None, allocSample, out var outSample, out _);
                if (hr == MfRuntime.MF_E_TRANSFORM_NEED_MORE_INPUT)
                    break;
                if (hr == MfRuntime.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    SelectNv12OutputType();
                    continue;
                }
                if (hr < 0)
                    Marshal.ThrowExceptionForHR(hr);

                if (outSample != null)
                {
                    if (ConvertSampleToBgra(outSample))
                    {
                        bgra = _bgra;
                        width = _width;
                        height = _height;
                        gotFrame = true;
                    }
                    if (provides)
                        outSample.Dispose();
                }
            }
            finally
            {
                allocMem?.Dispose();
                allocSample?.Dispose();
            }
        }

        return gotFrame;
    }

    private unsafe bool ConvertSampleToBgra(IMFSample sample)
    {
        if (_width <= 0 || _height <= 0)
            return false;

        using var buffer = sample.ConvertToContiguousBuffer();
        if (buffer.CurrentLength == 0)
            return false;

        int bgraSize = _width * 4 * _height;
        if (_bgra.Length != bgraSize)
            _bgra = new byte[bgraSize];

        int codedH = Math.Max(_height, _codedHeight);
        if (_offsetX < 0 || _offsetY < 0 || _offsetY + _height > codedH)
            return false;

        using var buf2d = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        if (buf2d != null)
        {
            buf2d.Lock2D(out IntPtr scan0, out int pitch);
            try
            {
                if (pitch <= 0 || _offsetX + _width > pitch)
                    return false;
                Nv12ToBgra((byte*)scan0, pitch, codedH, _offsetX, _offsetY, _width, _height, _bgra);
                return true;
            }
            finally
            {
                buf2d.Unlock2D();
            }
        }
        else
        {
            buffer.Lock(out IntPtr ptr, out _, out int curLen);
            try
            {
                int pitch = Math.Max(_width, _stride);
                long minBytes = (long)pitch * codedH + (long)pitch * ((codedH + 1) / 2);
                if (_offsetX + _width <= pitch && curLen >= minBytes)
                {
                    Nv12ToBgra((byte*)ptr, pitch, codedH, _offsetX, _offsetY, _width, _height, _bgra);
                    return true;
                }
                return false;
            }
            finally
            {
                buffer.Unlock();
            }
        }
    }

    internal static unsafe void Nv12ToBgra(byte[] nv12, int pitch, int codedHeight, int width, int height, byte[] bgra)
    {
        fixed (byte* p = nv12)
            Nv12ToBgra(p, pitch, codedHeight, 0, 0, width, height, bgra);
    }

    private static unsafe void Nv12ToBgra(byte* nv12, int pitch, int codedHeight, int offsetX, int offsetY, int width, int height, byte[] bgra)
    {
        byte* yPlane = nv12;
        byte* uvPlane = nv12 + pitch * codedHeight;

        // Use BT.709 limited-range coefficients for HD (>= 720p), BT.601 for SD.
        bool bt709 = height >= 720;
        int crToR = bt709 ? 459 : 409;
        int cbToG = bt709 ? 55 : 100;
        int crToG = bt709 ? 136 : 208;
        int cbToB = bt709 ? 541 : 516;

        fixed (byte* dstBase = bgra)
        {
            for (int y = 0; y < height; y++)
            {
                int srcY = y + offsetY;
                byte* yRow = yPlane + srcY * pitch + offsetX;
                byte* uvRow = uvPlane + (srcY >> 1) * pitch + (offsetX & ~1);
                byte* dst = dstBase + y * width * 4;

                for (int x = 0; x < width; x++)
                {
                    int c = yRow[x] - 16;
                    int uvIdx = x & ~1;
                    int d = uvRow[uvIdx] - 128;
                    int e = uvRow[uvIdx + 1] - 128;

                    int y298 = 298 * c;
                    int r = (y298 + crToR * e + 128) >> 8;
                    int g = (y298 - cbToG * d - crToG * e + 128) >> 8;
                    int b = (y298 + cbToB * d + 128) >> 8;

                    dst[0] = (byte)(b < 0 ? 0 : (b > 255 ? 255 : b));
                    dst[1] = (byte)(g < 0 ? 0 : (g > 255 ? 255 : g));
                    dst[2] = (byte)(r < 0 ? 0 : (r > 255 ? 255 : r));
                    dst[3] = 255;
                    dst += 4;
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _decoder.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0); } catch { }
        try { _decoder.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0); } catch { }
        _decoder.Dispose();
    }
}
