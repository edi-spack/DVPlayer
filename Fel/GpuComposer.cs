using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace DVPlayer.Fel;

/// <summary>A decoded layer: a P010 texture (our own copy, readable by shaders) and the picture's size.</summary>
internal sealed class LayerTexture : IDisposable
{
    public readonly ID3D11Texture2D Texture;
    public readonly ID3D11ShaderResourceView Luma, Chroma;
    public readonly int TextureWidth, TextureHeight;
    public int Width, Height;     // the picture (the texture can be a little larger)
    public long Time;

    public LayerTexture(ID3D11Device device, int width, int height)
    {
        TextureWidth = width;
        TextureHeight = height;
        Texture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = Format.P010,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        Luma = device.CreateShaderResourceView(Texture, new ShaderResourceViewDescription
        {
            Format = Format.R16_UInt, ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
        Chroma = device.CreateShaderResourceView(Texture, new ShaderResourceViewDescription
        {
            Format = Format.R16G16_UInt, ViewDimension = ShaderResourceViewDimension.Texture2D,
            Texture2D = new Texture2DShaderResourceView { MipLevels = 1 },
        });
    }

    public void Dispose()
    {
        Luma.Dispose();
        Chroma.Dispose();
        Texture.Dispose();
    }
}

/// <summary>
/// The Dolby Vision composer (ETSI GS CCM 001 V1.1.1, clause 5.4) on the GPU: base layer + enhancement layer + RPU →
/// the 12-bit HDR picture, as <see cref="CcmComposer"/> computes it on the CPU, sample for sample. Then
/// <see cref="ToRgb"/> turns the composed YCbCr into R'G'B' (PQ, BT.2020) for display.
/// </summary>
internal sealed class GpuComposer : IDisposable
{
    private const int LutWidth = 2048;
    private const int ParamInts = 1488; // the constant buffer of Composer.hlsl, in 4-byte units

    private readonly ID3D11Device _device;
    private readonly ID3D11ComputeShader _elVerticalLuma, _elVerticalChroma, _luma, _chroma, _toRgb;
    private readonly ID3D11Buffer _params;
    private readonly ID3D11Texture2D _lut;
    private readonly ID3D11ShaderResourceView _lutView;
    private readonly int[] _cb = new int[ParamInts];
    private readonly int[] _lutData = new int[LutWidth * 6];

    // Sized for the current picture.
    private int _w, _h, _elW, _elH;
    private ID3D11Texture2D? _outY, _outC, _elVY, _elVC;
    private ID3D11UnorderedAccessView? _outYUav, _outCUav, _elVYUav, _elVCUav;
    private ID3D11ShaderResourceView? _outYSrv, _outCSrv, _elVYSrv, _elVCSrv;

    public int Width => _w;
    public int Height => _h;
    public int HdrBits { get; private set; }

    public GpuComposer(ID3D11Device device)
    {
        _device = device;
        string source = Shader("Composer.hlsl");
        ID3D11ComputeShader Compile(string entry)
        {
            var bytecode = Compiler.Compile(source, entry, "Composer.hlsl", "cs_5_0", ShaderFlags.OptimizationLevel3);
            return _device.CreateComputeShader(bytecode.Span);
        }
        _elVerticalLuma = Compile("ElVerticalLuma");
        _elVerticalChroma = Compile("ElVerticalChroma");
        _luma = Compile("ComposeLuma");
        _chroma = Compile("ComposeChroma");
        _toRgb = Compile("ToRgb");
        _params = _device.CreateBuffer(new BufferDescription(ParamInts * 4, BindFlags.ConstantBuffer, ResourceUsage.Default));
        _lut = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = LutWidth, Height = 6, MipLevels = 1, ArraySize = 1, Format = Format.R32_SInt,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        _lutView = _device.CreateShaderResourceView(_lut);
    }

    /// <summary>The source of a shader embedded in the program.</summary>
    public static string Shader(string name)
    {
        using var s = typeof(GpuComposer).Assembly.GetManifestResourceStream(name)
                      ?? throw new InvalidOperationException($"{name} is not embedded");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    private (ID3D11Texture2D, ID3D11UnorderedAccessView, ID3D11ShaderResourceView) Plane(int w, int h, Format format)
    {
        var tex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.UnorderedAccess,
        });
        return (tex, _device.CreateUnorderedAccessView(tex), _device.CreateShaderResourceView(tex));
    }

    private void EnsureSize(int w, int h, int elW, int elH)
    {
        if (w == _w && h == _h && elW == _elW && elH == _elH && _outY != null) return;
        ReleasePlanes();
        _w = w; _h = h; _elW = elW; _elH = elH;
        int cw = (w + 1) / 2, ch = (h + 1) / 2;
        (_outY, _outYUav, _outYSrv) = Plane(w, h, Format.R16_UInt);
        (_outC, _outCUav, _outCSrv) = Plane(cw, ch, Format.R16G16_UInt);
        if (elW > 0)
        {
            (_elVY, _elVYUav, _elVYSrv) = Plane(elW, h, Format.R16_UInt);
            (_elVC, _elVCUav, _elVCSrv) = Plane((elW + 1) / 2, ch, Format.R16G16_UInt);
        }
    }

    private void ReleasePlanes()
    {
        foreach (var d in new IDisposable?[] { _outYUav, _outYSrv, _outY, _outCUav, _outCSrv, _outC, _elVYUav, _elVYSrv, _elVY, _elVCUav, _elVCSrv, _elVC })
            d?.Dispose();
        _outY = _outC = _elVY = _elVC = null;
        _outYUav = _outCUav = _elVYUav = _elVCUav = null;
        _outYSrv = _outCSrv = _elVYSrv = _elVCSrv = null;
        _w = _h = 0;
    }

    /// <summary>
    /// Composes one picture into the composer's output planes. <paramref name="el"/> is null when the picture has no
    /// enhancement layer (or the RPU disables the residual). Returns false, with the reason, if the metadata is
    /// outside what the composer handles.
    /// </summary>
    public bool Compose(ID3D11DeviceContext ctx, LayerTexture bl, LayerTexture? el, ComposerMetadata m, out string? reason)
    {
        reason = m.Unsupported();
        if (reason != null) return false;
        bool residual = !m.DisableResidual && el != null;
        int ratio = 0;
        if (residual)
        {
            if (el!.Width == bl.Width && el.Height == bl.Height) ratio = 1;
            else if (2 * el.Width >= bl.Width && 2 * el.Width <= bl.Width + 1 && 2 * el.Height >= bl.Height && 2 * el.Height <= bl.Height + 1) ratio = 2;
            else { reason = $"an enhancement layer of {el.Width}x{el.Height} for a base layer of {bl.Width}x{bl.Height}"; return false; }
        }
        EnsureSize(bl.Width, bl.Height, ratio == 2 ? el!.Width : 0, ratio == 2 ? el!.Height : 0);
        HdrBits = m.HdrBits;
        FillTables(m);
        FillParams(m, bl, residual ? el : null, ratio);
        ctx.UpdateSubresource(_lutData, _lut, 0, LutWidth * 4, 0);
        ctx.UpdateSubresource(_cb, _params);

        ctx.CSSetConstantBuffer(0, _params);
        ctx.CSSetShaderResources(0, new[] { bl.Luma, bl.Chroma, el?.Luma, el?.Chroma, _lutView });
        if (ratio == 2)
        {
            ctx.CSSetUnorderedAccessViews(2, new[] { _elVYUav!, _elVCUav! });
            ctx.CSSetShader(_elVerticalLuma);
            ctx.Dispatch(Groups(el!.Width), Groups(bl.Height), 1);
            ctx.CSSetShader(_elVerticalChroma);
            ctx.Dispatch(Groups((el.Width + 1) / 2), Groups((bl.Height + 1) / 2), 1);
            ctx.CSSetUnorderedAccessViews(2, new ID3D11UnorderedAccessView[] { null!, null! });
            ctx.CSSetShaderResources(5, new[] { _elVYSrv!, _elVCSrv! });
        }
        ctx.CSSetUnorderedAccessViews(0, new[] { _outYUav!, _outCUav! });
        ctx.CSSetShader(_luma);
        ctx.Dispatch(Groups(bl.Width), Groups(bl.Height), 1);
        ctx.CSSetShader(_chroma);
        ctx.Dispatch(Groups((bl.Width + 1) / 2), Groups((bl.Height + 1) / 2), 1);
        Unbind(ctx);
        return true;
    }

    /// <summary>The composed picture as R'G'B' (PQ, BT.2020) into an R16G16B16A16_UNORM texture of the picture's size.</summary>
    public void ToRgb(ID3D11DeviceContext ctx, DisplayMetadata dm, ID3D11UnorderedAccessView rgb, int chromaLocation = 0)
    {
        var f = MemoryMarshal.Cast<int, float>(_cb.AsSpan());
        // H.273 chroma sample location type: horizontally co-sited (even types) or centred; vertically centred
        // (0, 1), top (2, 3) or bottom (4, 5).
        f[1484] = (chromaLocation & 1) == 1 ? 0.5f : 0f;
        f[1485] = chromaLocation switch { 2 or 3 => 0f, 4 or 5 => 1f, _ => 0.5f };
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++) f[1468 + 4 * r + c] = (float)dm.YccToRgb[3 * r + c];
        for (int c = 0; c < 3; c++) f[1480 + c] = (float)dm.YccOffsets[c];
        ctx.UpdateSubresource(_cb, _params);
        ctx.CSSetConstantBuffer(0, _params);
        ctx.CSSetShaderResources(7, new[] { _outYSrv!, _outCSrv! });
        ctx.CSSetUnorderedAccessView(4, rgb);
        ctx.CSSetShader(_toRgb);
        ctx.Dispatch(Groups(_w), Groups(_h), 1);
        Unbind(ctx);
    }

    private static void Unbind(ID3D11DeviceContext ctx)
    {
        ctx.CSSetShader(null);
        ctx.CSSetShaderResources(0, new ID3D11ShaderResourceView[9]);
        ctx.CSSetUnorderedAccessViews(0, new ID3D11UnorderedAccessView[5]);
    }

    private static uint Groups(int n) => (uint)((n + 15) / 16);

    /// <summary>Rows 0-2: the polynomial mapping of every BL code (pieces that are polynomials); rows 3-5: the NLQ of
    /// every code the up-sampled EL can have (the filters overshoot a 10-bit code to at most about 1406).</summary>
    private void FillTables(ComposerMetadata m)
    {
        Array.Clear(_lutData);
        int codes = 1 << m.BlBits;
        for (int c = 0; c < 3; c++)
        {
            var cv = m.Curves[c];
            for (int s = 0; s < codes; s++)
            {
                int idx = CcmComposer.PivotIndex(cv, s);
                if (cv.Pieces[idx].MappingIdc == 0) _lutData[c * LutWidth + s] = CcmComposer.MapPoly(m, cv, idx, s);
            }
        }
        if (!m.DisableResidual)
            for (int c = 0; c < 3; c++)
                for (int e = 0; e < LutWidth; e++) _lutData[(3 + c) * LutWidth + e] = CcmComposer.Nlq(m, c, e);
    }

    private void FillParams(ComposerMetadata m, LayerTexture bl, LayerTexture? el, int ratio)
    {
        var cb = _cb;
        Array.Clear(cb, 0, 1468);
        cb[0] = bl.Width; cb[1] = bl.Height;
        cb[2] = el?.Width ?? 0; cb[3] = el?.Height ?? 0;
        cb[4] = m.HdrBits; cb[5] = m.BlBits; cb[6] = el != null ? 1 : 0; cb[7] = ratio;
        cb[8] = 4 + m.Denom; cb[9] = 16 - m.BlBits; cb[10] = 16 - m.ElBits;
        for (int c = 0; c < 3; c++)
        {
            cb[12 + c] = m.Curves[c].Pivots[0];
            cb[16 + c] = m.Curves[c].Pivots[^1];
            cb[20 + c] = m.Curves[c].Pieces.Length;
        }
        for (int ci = 0; ci < 2; ci++)
        {
            var cv = m.Curves[1 + ci];
            int mask = 0;
            for (int i = 0; i < cv.Pieces.Length; i++)
            {
                var p = cv.Pieces[i];
                if (p.MappingIdc == 1) mask |= 1 << i;
                cb[44 + 8 * ci + i] = p.MappingIdc == 1 ? p.MmrOrder : 0;
                if (p.MappingIdc != 1) continue;
                for (int k = 0; k < 22; k++)
                {
                    long coef = k == 0 ? p.MmrConstant : k <= 7 * p.MmrOrder ? p.Mmr[(k - 1) / 7, (k - 1) % 7] : 0;
                    int at = 60 + 4 * ((ci * 8 + i) * 22 + k);
                    cb[at] = (int)(coef & 0xFFFF);
                    cb[at + 1] = (int)((coef >> 16) & 0xFFFF);
                    cb[at + 2] = (int)(coef >> 32);
                }
            }
            cb[24 + 1 + ci] = mask;
            for (int i = 1; i < cv.Pivots.Length - 1; i++) cb[28 + 8 * ci + (i - 1)] = cv.Pivots[i];
        }
    }

    public void Dispose()
    {
        ReleasePlanes();
        _lutView.Dispose();
        _lut.Dispose();
        _params.Dispose();
        _elVerticalLuma.Dispose();
        _elVerticalChroma.Dispose();
        _luma.Dispose();
        _chroma.Dispose();
        _toRgb.Dispose();
    }

    /// <summary>The composed planes (12-bit codes in R16_UINT / R16G16_UINT), for tests.</summary>
    public ID3D11Texture2D OutY => _outY!;
    public ID3D11Texture2D OutC => _outC!;
}
