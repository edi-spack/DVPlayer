using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;

namespace DVPlayer.Fel;

/// <summary>One picture from <see cref="HevcDecoder"/>: valid only inside the callback that receives it.</summary>
internal readonly record struct DecodedPicture(ID3D11Texture2D Texture, int Subresource, long Time, int Width, int Height);

/// <summary>
/// Windows' own HEVC decoder (the Media Foundation transform of "HEVC Video Extensions"), decoding on the graphics
/// card through Direct3D 11 (or the AV1 one of "AV1 Video Extension", for Dolby Vision profile 10). Access units go in as
/// Annex B byte streams (AV1: temporal units of OBUs) with their presentation time; pictures come
/// out in display order as P010 (10-bit) or NV12 (8-bit) textures with the time of the access unit they came in with.
/// DV Player uses two: one for the base layer and one for the enhancement layer of Dolby Vision profile 7.
/// </summary>
internal sealed class HevcDecoder : IDisposable
{
    private static readonly Guid CategoryVideoDecoder = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    private static readonly Guid MajorVideo = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid FormatHevc = new("43564548-0000-0010-8000-00aa00389b71");
    public static readonly Guid FormatAv1 = new("31305641-0000-0010-8000-00aa00389b71");  // MFVideoFormat_AV1
    public static readonly Guid FormatP010 = new("30313050-0000-0010-8000-00aa00389b71");
    public static readonly Guid FormatNv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid KeyMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid KeySubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid KeyFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid KeyAperture = new("d7388766-18fe-48c6-a177-ee894867c8c4"); // MF_MT_MINIMUM_DISPLAY_APERTURE
    private static readonly Guid KeyD3D11Aware = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");   // MF_SA_D3D11_AWARE
    private static readonly Guid KeyMinOutputSamples = new("851745d5-c3d6-476d-9527-498ef2d10d18"); // MF_SA_MINIMUM_OUTPUT_SAMPLE_COUNT
    private static readonly Guid KeyLowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");  // MF_LOW_LATENCY
    private static readonly Guid IidTexture2D = typeof(ID3D11Texture2D).GUID;

    // MFT_MESSAGE_TYPE values
    private const TMessageType MsgFlush = 0, MsgDrain = (TMessageType)1, MsgSetD3DManager = (TMessageType)2,
        MsgBeginStreaming = (TMessageType)0x10000000, MsgEndStreaming = (TMessageType)0x10000001,
        MsgEndOfStream = (TMessageType)0x10000002, MsgStartOfStream = (TMessageType)0x10000003;
    private const int MftEnumSync = 0x1, MftEnumHardware = 0x4, MftEnumLocal = 0x80, MftEnumSortAndFilter = 0x40;
    private const int ProvidesSamples = 0x100; // MFT_OUTPUT_STREAM_PROVIDES_SAMPLES
    private static readonly Result NeedMoreInput = new(unchecked((int)0xC00D6D72));
    private static readonly Result StreamChange = new(unchecked((int)0xC00D6D61));
    private static readonly Result NotAccepting = new(unchecked((int)0xC00D36B5)); // MF_E_NOTACCEPTING

    private readonly IMFTransform _mft;
    private readonly bool _providesSamples;
    private int _width, _height;
    private bool _outputSet;

    /// <summary>The decoder's name, for the log and the info dialog.</summary>
    public string Name { get; }
    private readonly string _label = "";
    public Guid OutputFormat { get; private set; }

    public HevcDecoder(IMFDXGIDeviceManager manager, int width, int height, string label) : this(manager, width, height, label, FormatHevc) { }

    /// <summary>A decoder for <paramref name="format"/>: <see cref="FormatHevc"/> or <see cref="FormatAv1"/> (temporal units of OBUs).</summary>
    public HevcDecoder(IMFDXGIDeviceManager manager, int width, int height, string label, Guid format)
    {
        MediaFactory.MFStartup(true).CheckError();
        // Synchronous decoders only (the Microsoft one is): with the Direct3D manager it decodes on the graphics card.
        using var found = MediaFactory.MFTEnumEx(CategoryVideoDecoder, MftEnumSync | MftEnumLocal | MftEnumSortAndFilter,
            new RegisterTypeInfo { GuidMajorType = MajorVideo, GuidSubtype = format }, null);
        IMFTransform? mft = null;
        string name = "";
        foreach (var activate in found)
        {
            try
            {
                name = activate.GetString(new Guid("314ffbae-5b41-4c95-9c19-4e7d586face3")); // MFT_FRIENDLY_NAME_Attribute
            }
            catch { name = format == FormatAv1 ? "AV1 decoder" : "HEVC decoder"; }
            try
            {
                mft = activate.ActivateObject<IMFTransform>();
                if (MediaFactory.MFGetAttributeUInt32(mft.Attributes, KeyD3D11Aware, 0) != 0) break;
                AppLog.Write($"{label}: {name} is not Direct3D 11 aware, skipped");
                mft.Dispose();
                mft = null;
            }
            catch (Exception ex) { AppLog.Write($"{label}: {name} failed to load: {ex.Message}"); mft = null; }
        }
        _mft = mft ?? throw new NotSupportedException(format == FormatAv1
            ? "no AV1 decoder that decodes on the graphics card (install \"AV1 Video Extension\")"
            : "no HEVC decoder that decodes on the graphics card (install \"HEVC Video Extensions\")");
        Name = name;
        _label = label;

        _mft.ProcessMessage(MsgSetD3DManager, (nuint)manager.NativePointer);
        try { _mft.Attributes.Set(KeyLowLatency, 0u); } catch { }
        try { _mft.GetOutputStreamAttributes(0).Set(KeyMinOutputSamples, 4u); } catch { }

        using var input = MediaFactory.MFCreateMediaType();
        input.Set(KeyMajorType, MajorVideo);
        input.Set(KeySubtype, format);
        // The decoder refuses an output type until it knows the frame size (a wrong one is corrected by a stream change).
        MediaFactory.MFSetAttributeSize(input, KeyFrameSize, (uint)width, (uint)height).CheckError();
        _mft.SetInputType(0, input, 0);
        SetOutputType();
        // Asked before an output type is set, the Microsoft decoder crashes.
        _providesSamples = (OutputStreamFlags(_mft) & ProvidesSamples) != 0;
        if (!_providesSamples) throw new NotSupportedException($"{name} does not provide its output samples");
        _mft.ProcessMessage(MsgBeginStreaming, 0);
        _mft.ProcessMessage(MsgStartOfStream, 0);
        AppLog.Write($"{label}: {name}, output {(OutputFormat == FormatP010 ? "P010" : "NV12")}");
    }

    /// <summary>
    /// IMFTransform::GetOutputStreamInfo (vtable slot 7), called directly: Vortice's binding returns the structure by
    /// value, which does not match the method's signature, and crashes.
    /// </summary>
    private static unsafe int OutputStreamFlags(IMFTransform mft)
    {
        var info = stackalloc int[3]; // MFT_OUTPUT_STREAM_INFO: dwFlags, cbSize, cbAlignment
        var vtbl = *(void***)mft.NativePointer;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, int*, int>)vtbl[7])(mft.NativePointer, 0, info);
        Marshal.ThrowExceptionForHR(hr);
        return info[0];
    }

    /// <summary>Picks P010 (10-bit) where the decoder offers it, otherwise NV12.</summary>
    private void SetOutputType()
    {
        IMFMediaType? chosen = null;
        for (int i = 0; ; i++)
        {
            IMFMediaType type;
            try { type = _mft.GetOutputAvailableType(0, i); } catch { break; }
            Guid sub = type.GetGUID(KeySubtype);
            if (sub == FormatP010) { chosen?.Dispose(); chosen = type; break; }
            if (sub == FormatNv12 && chosen == null) { chosen = type; continue; }
            type.Dispose();
        }
        if (chosen == null) throw new NotSupportedException("the decoder offers neither P010 nor NV12");
        _mft.SetOutputType(0, chosen, 0);
        OutputFormat = chosen.GetGUID(KeySubtype);
        if (MediaFactory.MFGetAttributeSize(chosen, KeyFrameSize, out uint w, out uint h).Success) { _width = (int)w; _height = (int)h; }
        // The frame size is the coded size (e.g. 1920x1088); the picture is the stream's conformance window, which the
        // decoder gives as the minimum display aperture (MFVideoArea: two MFOffsets, then SIZE).
        try
        {
            var area = chosen.GetBlob(KeyAperture);
            int x = BitConverter.ToInt16(area, 2), y = BitConverter.ToInt16(area, 6);
            int cx = BitConverter.ToInt32(area, 8), cy = BitConverter.ToInt32(area, 12);
            if (area.Length >= 16 && x == 0 && y == 0 && cx > 0 && cy > 0 && cx <= _width && cy <= _height) { _width = cx; _height = cy; }
        }
        catch { /* no aperture: the frame size is the picture */ }
        chosen.Dispose();
        _outputSet = true;
        AppLog.Write($"{_label}: output {(OutputFormat == FormatP010 ? "P010" : OutputFormat == FormatNv12 ? "NV12" : OutputFormat.ToString())} {_width}x{_height}");
    }

    /// <summary>Decodes one access unit (Annex B, or an AV1 temporal unit), giving every picture that comes out to <paramref name="output"/>.</summary>
    public void Decode(byte[] annexB, int length, long time, Action<DecodedPicture> output)
    {
        using var buffer = MediaFactory.MFCreateMemoryBuffer(length);
        buffer.Lock(out IntPtr data, out _, out _);
        System.Runtime.InteropServices.Marshal.Copy(annexB, 0, data, length);
        buffer.Unlock();
        buffer.CurrentLength = length;
        using var sample = MediaFactory.MFCreateSample();
        sample.AddBuffer(buffer);
        sample.SampleTime = time;
        while (true)
        {
            try
            {
                _mft.ProcessInput(0, sample, 0);
                break;
            }
            catch (SharpGenException ex) when (ex.ResultCode == NotAccepting)
            {
                // The decoder has pictures to hand out first.
                if (!Drain(output)) throw;
            }
        }
        Drain(output);
    }

    /// <summary>Ends the stream: the pictures the decoder still holds come out.</summary>
    public void EndOfStream(Action<DecodedPicture> output)
    {
        _mft.ProcessMessage(MsgEndOfStream, 0);
        _mft.ProcessMessage(MsgDrain, 0);
        Drain(output);
        _mft.ProcessMessage(MsgStartOfStream, 0);
    }

    /// <summary>Forgets everything in the decoder (after a seek: the next access unit must be a random access point).</summary>
    public void Flush() => _mft.ProcessMessage(MsgFlush, 0);

    /// <summary>Takes every picture the decoder has ready. Returns true if there was at least one.</summary>
    private bool Drain(Action<DecodedPicture> output)
    {
        bool any = false;
        while (true)
        {
            var buffer = new OutputDataBuffer { StreamID = 0 };
            Result r = _mft.ProcessOutput(ProcessOutputFlags.None, 1, ref buffer, out _);
            if (r == NeedMoreInput) { buffer.Events?.Dispose(); return any; }
            if (r == StreamChange)
            {
                buffer.Events?.Dispose();
                SetOutputType();
                continue;
            }
            r.CheckError();
            using var sample = buffer.Sample;
            buffer.Events?.Dispose();
            if (sample == null) continue;
            long time = sample.SampleTime;
            using var mb = sample.GetBufferByIndex(0);
            using var dxgi = mb.QueryInterface<IMFDXGIBuffer>();
            var texture = new ID3D11Texture2D(dxgi.GetResource(IidTexture2D));
            try
            {
                var desc = texture.Description;
                int w = _width > 0 ? _width : (int)desc.Width, h = _height > 0 ? _height : (int)desc.Height;
                output(new DecodedPicture(texture, (int)dxgi.SubresourceIndex, time, w, h));
            }
            finally { texture.Dispose(); }
            any = true;
        }
    }

    public void Dispose()
    {
        try { _mft.ProcessMessage(MsgEndStreaming, 0); } catch { }
        try { _mft.ProcessMessage(MsgSetD3DManager, 0); } catch { }
        _mft.Dispose();
    }
}
