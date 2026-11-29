using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace XStream.Core.Video;

/// <summary>
/// XStream's own Direct3D 11 renderer for Windows (the ROG Ally), replacing SDL's renderer for the video:
///  - Zero-copy: the hardware decoder decodes on this device, and each picture is copied GPU-to-GPU from
///    the decoder's texture into ours (about 0.1 ms) instead of GPU -> system memory -> GPU every frame.
///  - Clarity boost runs in the pixel shader (same halo-free formula as <see cref="Sharpen"/>), so it costs
///    the CPU nothing.
///  - BT.709 limited-range colour conversion in the shader, Fit / Fill / Stretch by viewport and UV rect,
///    and the menu overlay alpha-blended on top.
///  - Windows HDR: when the window's display is in HDR mode, the swap chain switches to scRGB (FP16, linear,
///    BT.709 primaries where 1.0 = 80 nits) and the picture is drawn at Windows' "SDR content brightness", so a
///    normal stream looks as it should instead of dim and grey. HDR boost optionally lifts its highlights toward
///    the display's peak. HDR streams (PQ, BT.2020) are drawn at their real brightness there, and tone-mapped to
///    SDR on SDR displays.
/// Flip-model swap chain, at most one queued frame. All calls on the window's (main) thread, except that
/// the decoder uses the same device from its own thread (the device is multithread-protected).
/// </summary>
internal sealed unsafe class D3D11Renderer : IVideoRenderer
{
    public float ColorFlags { get; set; }
    public bool Enhance { get; set; } = true;
    public float[]? ColorMatrix { get; set; }
    public bool HdrBoost { get; set; }
    public bool HdrContent { get; set; }
    private const string Shaders = """
        Texture2D<float>  texY  : register(t0);
        Texture2D<float2> texUV : register(t1);
        Texture2D<float>  texU  : register(t1);
        Texture2D<float>  texV  : register(t2);
        Texture2D<float4> texOv : register(t0);
        SamplerState samp : register(s0);
        cbuffer Params : register(b0)
        {
            float2 texel;     // one source pixel in UV units
            float  sharpen;   // k/16 (0 = off)
            float  pad;
            float2 uvScale;   // Fill crops the picture: uv = uvOffset + uv * uvScale
            float2 uvOffset;
            float2 foot;      // the source area one screen pixel covers, in UV units
            float2 pad2;     // x: 1 = Enhance (edge-aware upscaling when enlarging), y: 1 = colour filter on
            float4 cm0;      // colour filter matrix rows (linear RGB; see ColorFilters). Same layout as the Metal struct.
            float4 cm1;
            float4 cm2;
            float4 hdrA;     // x: output (0 SDR, 1 scRGB), y: SDR white (scRGB units, 1 = 80 nits), z: 1 = HDR content (PQ, BT.2020), w: HDR boost (0-1)
            float4 hdrB;     // x: display peak (scRGB units), y: 1 = 10-bit picture
        };
        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };

        // One triangle covering the viewport; no vertex buffer.
        VSOut VSMain(uint id : SV_VertexID)
        {
            VSOut o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.uv = uv;
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        // Clarity boost: c + k/16 * (4c - up - down - left - right), clamped to those five pixels' range
        // (steeper edges, no halos), exactly like the CPU version.
        float Luma(float2 uv)
        {
            float c = texY.SampleLevel(samp, uv, 0);
            if (sharpen <= 0) return c;
            float n = texY.SampleLevel(samp, uv + float2(0, -texel.y), 0);
            float s = texY.SampleLevel(samp, uv + float2(0,  texel.y), 0);
            float e = texY.SampleLevel(samp, uv + float2( texel.x, 0), 0);
            float w = texY.SampleLevel(samp, uv + float2(-texel.x, 0), 0);
            float lo = min(c, min(min(n, s), min(e, w)));
            float hi = max(c, max(max(n, s), max(e, w)));
            return clamp(c + sharpen * (4 * c - n - s - e - w), lo, hi);
        }

        // Colour-blind filter: one 3x3 matrix on linear light, last of all (after scaling, Enhance and Clarity).
        // Skipped when off.
        float3 ColorFilterGamma(float3 rgb)
        {
            if (pad2.y < 0.5) return rgb;
            float3 lin = pow(rgb, 2.2);
            lin = float3(dot(cm0.xyz, lin), dot(cm1.xyz, lin), dot(cm2.xyz, lin));
            return pow(saturate(lin), 1.0 / 2.2);
        }

        float3 ColorFilter(float3 lin)  // linear light (tone-mapped HDR)
        {
            if (pad2.y < 0.5) return lin;
            return saturate(float3(dot(cm0.xyz, lin), dot(cm1.xyz, lin), dot(cm2.xyz, lin)));
        }

        // ---- Output: SDR as it was, or scRGB on an HDR display ----
        float3 SrgbToLinear(float3 c) { return c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4); }
        float3 LinearToSrgb(float3 c) { c = saturate(c); return c <= 0.0031308 ? c * 12.92 : 1.055 * pow(c, 1.0 / 2.4) - 0.055; }

        // SMPTE ST 2084 (PQ): signal 0-1 -> nits.
        float3 PqToNits(float3 e)
        {
            float3 p = pow(max(e, 0), 1.0 / 78.84375);
            return 10000.0 * pow(max(p - 0.8359375, 0) / (18.8515625 - 18.6875 * p), 1.0 / 0.1593017578125);
        }

        // BT.2020 -> BT.709 primaries (linear light). Out-of-gamut colours go negative, which scRGB keeps.
        float3 Bt2020To709(float3 c)
        {
            return float3(dot(float3( 1.6605, -0.5876, -0.0728), c),
                          dot(float3(-0.1246,  1.1329, -0.0083), c),
                          dot(float3(-0.0182, -0.1006,  1.1187), c));
        }

        // HDR -> SDR when the display can't show HDR: reference white (203 nits) is 1.0; everything up to 0.75 stays
        // as it is, and brighter is compressed smoothly into what's left (on the brightest channel, so hues hold):
        // reference white lands at 0.91, 1000 nits just under 1.0.
        float3 ToneMapToSdr(float3 nits)
        {
            float3 x = max(nits / 203.0, 0);
            float m = max(x.r, max(x.g, x.b));
            if (m <= 0.75) return x;
            float mapped = 0.75 + 0.25 * (1 - exp(-(m - 0.75) / 0.25));
            return x * (mapped / m);
        }

        // SDR on an HDR display, HDR boost: lift what's already bright toward the display's peak (a little inverse
        // tone mapping), leaving skin tones, shadows and the interface where they were.
        float3 Boost(float3 lin)  // lin: SDR linear, 1 = SDR white
        {
            float peak = max(hdrB.x / max(hdrA.y, 1e-3), 1);
            float l = dot(lin, float3(0.2126, 0.7152, 0.0722));
            float t = smoothstep(0.55, 1.0, l);
            return lin * (1 + hdrA.w * t * t * (min(peak, 4) - 1));
        }

        // rgb: the picture as decoded (gamma-encoded BT.709 for SDR streams, PQ BT.2020 for HDR ones).
        float4 Output(float3 rgb)
        {
            if (hdrA.z > 0.5)
            {
                float3 nits = Bt2020To709(PqToNits(rgb));
                if (hdrA.x > 0.5) return float4(nits / 80.0, 1);
                return float4(LinearToSrgb(ColorFilter(ToneMapToSdr(nits))), 1);
            }
            if (hdrA.x < 0.5) return float4(rgb, 1);
            float3 lin = SrgbToLinear(rgb);
            if (hdrA.w > 0) lin = Boost(lin);
            return float4(lin * hdrA.y, 1);
        }

        // YUV -> RGB as the stream's SPS says: pad bit 0 = full range (else 16-235 luma, 16-240 chroma),
        // bit 1 = BT.601 matrix (else BT.709). The console normally sends BT.709 limited range.
        float4 ToRgb(float y, float2 cbcr)
        {
            int f = (int)(pad + 0.5);
            // 10-bit pictures (P010: the value in the top 10 of 16 bits) use 10-bit video levels: black 64, white 940,
            // chroma 512 +- 448. The 8-bit constants are slightly off for them, and PQ magnifies it into a tint.
            float s = hdrB.y > 0.5 ? 65535.0 / 64.0 : 255.0;
            if ((f & 1) == 0)
            {
                if (hdrB.y > 0.5) { y = (y * s - 64.0) / 876.0; cbcr = (cbcr * s - 512.0) / 896.0; }
                else { y = (y - 16.0 / 255.0) * (255.0 / 219.0); cbcr = (cbcr - 128.0 / 255.0) * (255.0 / 224.0); }
            }
            else cbcr = cbcr - (hdrB.y > 0.5 ? 512.0 / s : 128.0 / 255.0);
            if (hdrA.z > 0.5) // HDR10: BT.2020 non-constant luminance
                return Output(saturate(float3(y + 1.4746 * cbcr.y, y - 0.16455 * cbcr.x - 0.57135 * cbcr.y, y + 1.8814 * cbcr.x)));
            float3 rgb = (f & 2) != 0
                ? float3(y + 1.402 * cbcr.y, y - 0.344136 * cbcr.x - 0.714136 * cbcr.y, y + 1.772 * cbcr.x)
                : float3(y + 1.5748 * cbcr.y, y - 0.1873 * cbcr.x - 0.4681 * cbcr.y, y + 1.8556 * cbcr.x);
            return Output(ColorFilterGamma(saturate(rgb)));
        }

        // Shrinking the picture (1440p on a 1080p screen). One bilinear tap per screen pixel skips source pixels
        // and breaks text into jagged bits; averaging taps fixes that but softens. So luma is resampled properly:
        // a Catmull-Rom (bicubic) filter stretched over the area each screen pixel covers, reading the exact
        // source pixels under it. It keeps edges crisp (its small negative lobes) without aliasing. Clarity boost
        // then sharpens the result against a plain average, clamped so it can't overshoot (no halos).
        // Chroma is half resolution, so a few bilinear taps are plenty. 1:1 and enlarging stay one tap.
        float CatRom(float x)
        {
            x = abs(x);
            return x < 1 ? (1.5 * x - 2.5) * x * x + 1 : x < 2 ? ((-0.5 * x + 2.5) * x - 4) * x + 2 : 0;
        }

        float LumaShrink(float2 uv, float2 f)   // f: source pixels per screen pixel (> 1)
        {
            float2 size = 1.0 / texel;
            float2 p = uv * size - 0.5;
            int2 lo = (int2)floor(p - 2 * f) + 1, hi = (int2)floor(p + 2 * f);
            int2 maxp = (int2)size - 1;
            float sum = 0, wsum = 0, box = 0, mn = 1, mx = 0; int n = 0;
            [loop] for (int y = lo.y; y <= hi.y; y++)
            {
                float wy = CatRom((y - p.y) / f.y);
                [loop] for (int x = lo.x; x <= hi.x; x++)
                {
                    float v = texY.Load(int3(clamp(int2(x, y), 0, maxp), 0));
                    float w = wy * CatRom((x - p.x) / f.x);
                    sum += w * v; wsum += w;
                    if (abs(x - p.x) <= f.x + 0.5 && abs(y - p.y) <= f.y + 0.5) { box += v; n++; mn = min(mn, v); mx = max(mx, v); }
                }
            }
            float c = sum / max(wsum, 1e-4);
            if (sharpen <= 0 || n == 0) return saturate(c);
            box /= n;
            return clamp(c + sharpen * 4 * (c - box), min(mn, c), max(mx, c));
        }

        float2 ChromaShrink(float2 uv, float2 footUv, int which)
        {
            float2 c = 0;
            [unroll] for (int a = 0; a < 2; a++)
                [unroll] for (int b = 0; b < 2; b++)
                {
                    float2 q = uv + footUv * (float2((b + 0.5) / 2, (a + 0.5) / 2) - 0.5);
                    c += which == 0 ? texUV.SampleLevel(samp, q, 0) : float2(texU.SampleLevel(samp, q, 0), texV.SampleLevel(samp, q, 0));
                }
            return c / 4;
        }

        // Enlarging the picture (a 720p stream on a 1080p or larger screen), with Enhance on: luma is upscaled
        // edge-aware, after AMD FidelityFX Super Resolution 1's EASU (MIT licence; ffx_fsr1.h). Twelve source
        // pixels give the local edge direction and strength; a Lanczos-like kernel is stretched along the edge,
        // so lines and text stay sharp instead of going soft and stair-stepped. The result is clamped to the four
        // nearest pixels (no ringing). Clarity then lifts it a little against plain bilinear, clamped the same way.
        // Same as the Metal version.
        float EasuTex(int2 q, int2 maxp) { return texY.Load(int3(clamp(q, 0, maxp), 0)); }

        void EasuSet(inout float2 dir, inout float len, float w, float lA, float lB, float lC, float lD, float lE)
        {
            float dc = lD - lC, cb = lC - lB;
            float lenX = max(abs(dc), abs(cb)); lenX = lenX > 0 ? 1.0 / lenX : 0;
            float dirX = lD - lB;
            dir.x += dirX * w;
            lenX = saturate(abs(dirX) * lenX); len += lenX * lenX * w;
            float ec = lE - lC, ca = lC - lA;
            float lenY = max(abs(ec), abs(ca)); lenY = lenY > 0 ? 1.0 / lenY : 0;
            float dirY = lE - lA;
            dir.y += dirY * w;
            lenY = saturate(abs(dirY) * lenY); len += lenY * lenY * w;
        }

        void EasuTap(inout float aC, inout float aW, float2 off, float2 dir, float2 len2, float lob, float clp, float c)
        {
            float2 v = float2(off.x * dir.x + off.y * dir.y, off.x * -dir.y + off.y * dir.x) * len2;
            float d2 = min(dot(v, v), clp);
            float wB = 2.0 / 5.0 * d2 - 1, wA = lob * d2 - 1;
            wB *= wB; wA *= wA;
            wB = 25.0 / 16.0 * wB - (25.0 / 16.0 - 1.0);
            float w = wB * wA;
            aC += c * w; aW += w;
        }

        float LumaEnhance(float2 uv)
        {
            float2 size = 1.0 / texel;
            float2 pp = uv * size - 0.5;
            float2 fp = floor(pp); pp -= fp;
            int2 o = (int2)fp, maxp = (int2)size - 1;
            //    b c
            //  e f g h
            //  i j k l
            //    n o
            float b = EasuTex(o + int2(0, -1), maxp), c = EasuTex(o + int2(1, -1), maxp);
            float e = EasuTex(o + int2(-1, 0), maxp), f = EasuTex(o, maxp), g = EasuTex(o + int2(1, 0), maxp), h = EasuTex(o + int2(2, 0), maxp);
            float i = EasuTex(o + int2(-1, 1), maxp), j = EasuTex(o + int2(0, 1), maxp), k = EasuTex(o + int2(1, 1), maxp), l = EasuTex(o + int2(2, 1), maxp);
            float n = EasuTex(o + int2(0, 2), maxp), oo = EasuTex(o + int2(1, 2), maxp);
            float2 dir = float2(0, 0); float len = 0;
            EasuSet(dir, len, (1 - pp.x) * (1 - pp.y), b, e, f, g, j);
            EasuSet(dir, len, pp.x * (1 - pp.y), c, f, g, h, k);
            EasuSet(dir, len, (1 - pp.x) * pp.y, f, i, j, k, n);
            EasuSet(dir, len, pp.x * pp.y, g, j, k, l, oo);
            float dirR = dot(dir, dir);
            bool zro = dirR < 1.0 / 32768.0;
            dirR = zro ? 1 : rsqrt(dirR);
            dir.x = zro ? 1 : dir.x;
            dir *= dirR;
            len = len * 0.5; len *= len;
            float stretch = dot(dir, dir) / max(abs(dir.x), abs(dir.y));
            float2 len2 = float2(1 + (stretch - 1) * len, 1 - 0.5 * len);
            float lob = 0.5 + ((1.0 / 4.0 - 0.04) - 0.5) * len;
            float clp = 1.0 / lob;
            float aC = 0, aW = 0;
            EasuTap(aC, aW, float2( 0, -1) - pp, dir, len2, lob, clp, b);
            EasuTap(aC, aW, float2( 1, -1) - pp, dir, len2, lob, clp, c);
            EasuTap(aC, aW, float2(-1,  1) - pp, dir, len2, lob, clp, i);
            EasuTap(aC, aW, float2( 0,  1) - pp, dir, len2, lob, clp, j);
            EasuTap(aC, aW, float2( 0,  0) - pp, dir, len2, lob, clp, f);
            EasuTap(aC, aW, float2(-1,  0) - pp, dir, len2, lob, clp, e);
            EasuTap(aC, aW, float2( 1,  1) - pp, dir, len2, lob, clp, k);
            EasuTap(aC, aW, float2( 2,  1) - pp, dir, len2, lob, clp, l);
            EasuTap(aC, aW, float2( 2,  0) - pp, dir, len2, lob, clp, h);
            EasuTap(aC, aW, float2( 1,  0) - pp, dir, len2, lob, clp, g);
            EasuTap(aC, aW, float2( 1,  2) - pp, dir, len2, lob, clp, oo);
            EasuTap(aC, aW, float2( 0,  2) - pp, dir, len2, lob, clp, n);
            float mn = min(min(f, g), min(j, k)), mx = max(max(f, g), max(j, k));
            float r = clamp(aC / max(aW, 1e-5), mn, mx);
            if (sharpen <= 0) return r;
            float bil = lerp(lerp(f, g, pp.x), lerp(j, k, pp.x), pp.y);
            return clamp(r + sharpen * (r - bil), mn, mx); // EASU is already sharp: Clarity adds a little, not four times
        }

        bool Enlarging() { float2 f = foot / texel; return pad2.x > 0.5 && f.x > 0 && f.x < 0.95 && f.y < 0.95; }

        bool Shrinking(out float2 f) { f = foot / texel; return (f.x > 1.02 || f.y > 1.02) && f.x < 3 && f.y < 3; }

        float4 PSNv12(VSOut i) : SV_Target
        {
            float2 uv = uvOffset + i.uv * uvScale;
            float2 f;
            if (Enlarging()) return ToRgb(LumaEnhance(uv), texUV.SampleLevel(samp, uv, 0));
            if (!Shrinking(f)) return ToRgb(Luma(uv), texUV.SampleLevel(samp, uv, 0));
            return ToRgb(LumaShrink(uv, max(f, 1)), ChromaShrink(uv, foot, 0));
        }

        float4 PSI420(VSOut i) : SV_Target
        {
            float2 uv = uvOffset + i.uv * uvScale;
            float2 f;
            if (Enlarging()) return ToRgb(LumaEnhance(uv), float2(texU.SampleLevel(samp, uv, 0), texV.SampleLevel(samp, uv, 0)));
            if (!Shrinking(f)) return ToRgb(Luma(uv), float2(texU.SampleLevel(samp, uv, 0), texV.SampleLevel(samp, uv, 0)));
            return ToRgb(LumaShrink(uv, max(f, 1)), ChromaShrink(uv, foot, 1));
        }

        float4 PSOverlay(VSOut i) : SV_Target
        {
            float4 c = texOv.Sample(samp, i.uv);
            if (hdrA.x > 0.5) c.rgb = SrgbToLinear(c.rgb) * hdrA.y; // the menu at SDR white on an HDR display
            return c;
        }
        """;

    /// <summary>XSTREAM_SCALE=simple: one tap per screen pixel when shrinking (the old way; for comparison).</summary>
    private static readonly bool SimpleScaling = Environment.GetEnvironmentVariable("XSTREAM_SCALE") == "simple";

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Params
    {
        public float TexelX, TexelY, Sharpen, Pad, ScaleX, ScaleY, OffsetX, OffsetY, FootX, FootY, Pad2, Pad3;
        public fixed float Color[12]; // colour filter rows (float4 each); Pad3 = 1 turns it on
        public float OutHdr, SdrWhite, ContentHdr, Boost, Peak, Pad4, Pad5, Pad6; // hdrA, hdrB

        public void SetColor(float[]? rows)
        {
            Pad3 = rows is null ? 0 : 1;
            if (rows is not null) for (int i = 0; i < 12; i++) Color[i] = rows[i];
        }
    }

    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RawRect rect);
    [StructLayout(LayoutKind.Sequential)] private struct RawRect { public int Left, Top, Right, Bottom; }

    private readonly IntPtr _hwnd;
    private readonly bool _vsync;
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGISwapChain1 _swap = null!;
    // With VSync off, show each frame the moment it's ready. Without this a flip-model swap chain still waits for the
    // next refresh (half a refresh on average: ~8 ms at 60 Hz) even with a sync interval of 0.
    private bool _tearing;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11VertexShader _vs = null!;
    private ID3D11PixelShader _psNv12 = null!, _psI420 = null!, _psOverlay = null!;
    private ID3D11SamplerState _sampler = null!;
    private ID3D11BlendState _blend = null!;
    private ID3D11Buffer _params = null!;
    private int _outW, _outH;

    // Windows HDR: is the window's display in HDR mode, and how bright Windows draws SDR there.
    private bool _hdrOut;
    private float _sdrWhite = 1, _peak = 1; // scRGB units (1 = 80 nits)
    private long _nextHdrCheck;
    private Format BackFormat => _hdrOut ? Format.R16G16B16A16_Float : Format.B8G8R8A8_UNorm;
    /// <summary>The display is in HDR mode (Windows' "Use HDR"), so the picture is drawn in scRGB.</summary>
    public bool HdrOutput => _hdrOut;
    /// <summary>For the log: what the output is doing.</summary>
    public string HdrSummary => _hdrOut ? $"HDR display: scRGB, SDR white {_sdrWhite * 80:F0} nits, peak {_peak * 80:F0} nits{(HdrBoost ? ", HDR boost" : "")}" : "SDR display";

    // The current picture: NV12 (GPU copy target, or uploaded NV12) or three planes (uploaded I420).
    private ID3D11Texture2D? _nv12;           // Default usage, filled by CopySubresourceRegion from the decoder
    private ID3D11Texture2D? _y, _uv, _u, _v; // Dynamic, filled from system memory (software decode)
    private ID3D11ShaderResourceView? _srvY, _srvUV, _srvU, _srvV;
    private PlaneLayout _layout = PlaneLayout.Unsupported;
    private int _w, _h;

    private ID3D11Texture2D? _ovTex;
    private ID3D11ShaderResourceView? _ovSrv;
    private int _ovW, _ovH;

    public string Name { get; private set; } = "direct3d11";
    /// <summary>Native ID3D11Device pointer, for the decoder to decode on.</summary>
    public IntPtr DevicePointer => _device.NativePointer;
    public (int W, int H) OutputSize => (_outW, _outH);
    public bool HasPicture => _layout != PlaneLayout.Unsupported;

    private D3D11Renderer(IntPtr hwnd, bool vsync) { _hwnd = hwnd; _vsync = vsync; }

    public static D3D11Renderer? TryCreate(IntPtr hwnd, bool vsync, out string? error)
    {
        var r = new D3D11Renderer(hwnd, vsync);
        try { r.Init(); error = null; return r; }
        catch (Exception ex) { error = ex.Message; r.Dispose(); return null; }
    }

    private void Init()
    {
        FeatureLevel[] levels = [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0];
        // VideoSupport lets the hardware decoder use this device; retry without it (and on WARP) if refused.
        var attempts = new (DriverType type, DeviceCreationFlags flags)[]
        {
            (DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport),
            (DriverType.Hardware, DeviceCreationFlags.BgraSupport),
            (DriverType.Warp, DeviceCreationFlags.BgraSupport),
        };
        Exception? last = null;
        foreach (var (type, flags) in attempts)
        {
            try
            {
                D3D11.D3D11CreateDevice((IDXGIAdapter?)null, type, flags, levels, out ID3D11Device dev, out ID3D11DeviceContext ctx).CheckError();
                _device = dev!; _ctx = ctx!;
                if (type == DriverType.Warp) Name = "direct3d11 (WARP software)";
                break;
            }
            catch (Exception ex) { last = ex; }
        }
        if (_device is null) throw new InvalidOperationException("No Direct3D 11 device: " + last?.Message);

        // The decoder thread uses this device too.
        using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>()) mt?.SetMultithreadProtected(true);

        using (var dxgiDevice = _device.QueryInterface<IDXGIDevice1>())
        {
            dxgiDevice.MaximumFrameLatency = 1; // never queue frames behind the newest one
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();
            var desc = new SwapChainDescription1
            {
                Width = 0, Height = 0, // from the window
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0),
                SwapEffect = SwapEffect.FlipDiscard,
                Scaling = Scaling.Stretch,
                AlphaMode = AlphaMode.Ignore,
            };
            using (var f5 = factory.QueryInterfaceOrNull<IDXGIFactory5>())
                _tearing = !_vsync && f5 is not null && f5.PresentAllowTearing;
            if (_tearing) desc.Flags = SwapChainFlags.AllowTearing;
            _swap = factory.CreateSwapChainForHwnd(_device, _hwnd, desc);
            factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAltEnter); // full screen is SDL's borderless window
            using var adapterDesc = adapter.QueryInterfaceOrNull<IDXGIAdapter1>();
            if (adapterDesc is not null) Name += " - " + adapterDesc.Description1.Description.Trim();
            if (_tearing) Name += ", immediate present";
        }
        CheckHdr(force: true);
        CreateTarget();

        var vs = Compile("VSMain", "vs_4_0");
        _vs = _device.CreateVertexShader(vs.Span);
        _psNv12 = _device.CreatePixelShader(Compile("PSNv12", "ps_4_0").Span);
        _psI420 = _device.CreatePixelShader(Compile("PSI420", "ps_4_0").Span);
        _psOverlay = _device.CreatePixelShader(Compile("PSOverlay", "ps_4_0").Span);
        _sampler = _device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        var blend = new BlendDescription();
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.SourceAlpha, DestinationBlend = Blend.InverseSourceAlpha, BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One, DestinationBlendAlpha = Blend.InverseSourceAlpha, BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blend = _device.CreateBlendState(blend);
        _params = _device.CreateBuffer(new BufferDescription((uint)sizeof(Params), BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
    }

    private static ReadOnlyMemory<byte> Compile(string entry, string profile) =>
        Compiler.Compile(Shaders, entry, "xstream.hlsl", profile, ShaderFlags.OptimizationLevel3);

    private void CreateTarget()
    {
        GetClientRect(_hwnd, out var rc);
        _outW = Math.Max(1, rc.Right - rc.Left);
        _outH = Math.Max(1, rc.Bottom - rc.Top);
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(back);
    }

    /// <summary>Follow the window's size (full screen toggles, resizes) and its display's HDR mode.</summary>
    private void SyncSize()
    {
        GetClientRect(_hwnd, out var rc);
        int w = Math.Max(1, rc.Right - rc.Left), h = Math.Max(1, rc.Bottom - rc.Top);
        bool hdrChanged = CheckHdr(force: w != _outW || h != _outH);
        if (w == _outW && h == _outH && !hdrChanged) return;
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView?)null);
        _rtv?.Dispose(); _rtv = null;
        _swap.ResizeBuffers(0, (uint)w, (uint)h, hdrChanged ? BackFormat : Format.Unknown,
            _tearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None).CheckError();
        if (hdrChanged) ApplyColorSpace();
        CreateTarget();
    }

    // ---- Windows HDR ----------------------------------------------------------------------------------

    /// <summary>
    /// Look at the display the window is on (every 2 s, and on resizes: it may have moved to another display, or
    /// HDR was switched on or off). Returns true when the output has to change between SDR and scRGB. The first
    /// call (from Init, before the first frame) switches the swap chain itself.
    /// </summary>
    private bool CheckHdr(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now < _nextHdrCheck) return false;
        _nextHdrCheck = now + 2000;
        bool hdr = false; float peak = 1, white = 1;
        try
        {
            using var output = _swap.GetContainingOutput();
            using var o6 = output?.QueryInterfaceOrNull<IDXGIOutput6>();
            if (o6 is not null)
            {
                var d = o6.Description1;
                hdr = d.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
                peak = Math.Max(1, d.MaxLuminance / 80f);
                white = SdrWhiteLevel(d.DeviceName) ?? 200f / 80f; // Windows' default is about 200 nits
            }
        }
        catch { return false; } // keep whatever we had
        if (Environment.GetEnvironmentVariable("XSTREAM_HDR") is "off") hdr = false;
        _peak = peak; _sdrWhite = white;
        if (hdr == _hdrOut) return false;
        _hdrOut = hdr;
        if (_rtv is null) // Init: no target yet, switch now
        {
            _swap.ResizeBuffers(0, 0, 0, BackFormat, _tearing ? SwapChainFlags.AllowTearing : SwapChainFlags.None).CheckError();
            ApplyColorSpace();
            return false;
        }
        return true;
    }

    private void ApplyColorSpace()
    {
        using var s3 = _swap.QueryInterfaceOrNull<IDXGISwapChain3>();
        if (s3 is null) return;
        var cs = _hdrOut ? ColorSpaceType.RgbFullG10NoneP709 : ColorSpaceType.RgbFullG22NoneP709;
        if ((s3.CheckColorSpaceSupport(cs) & SwapChainColorSpaceSupportFlags.Present) != 0) s3.SetColorSpace1(cs);
    }

    // Windows' "SDR content brightness" for a display: DisplayConfigGetDeviceInfo's SDR white level, where 1000 is
    // 80 nits. The display is matched by its GDI name (\\.\DISPLAY1) between DXGI and the display configuration.
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayConfigPath[] pathArray, ref uint modes, [Out] DisplayConfigMode[] modeArray, IntPtr topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName info);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SdrWhiteLevelInfo info);
    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] private struct DeviceInfoHeader { public int Type; public int Size; public Luid AdapterId; public uint Id; }
    [StructLayout(LayoutKind.Sequential, Size = 72)] private struct DisplayConfigPath
    {
        public Luid SourceAdapter; public uint SourceId; public uint SourceModeIdx; public uint SourceStatus;
        public Luid TargetAdapter; public uint TargetId; // the rest isn't needed
    }
    [StructLayout(LayoutKind.Sequential, Size = 64)] private struct DisplayConfigMode { public int InfoType; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct SourceDeviceName
    {
        public DeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string GdiName;
    }
    [StructLayout(LayoutKind.Sequential)] private struct SdrWhiteLevelInfo { public DeviceInfoHeader Header; public uint SdrWhiteLevel; }

    private static float? SdrWhiteLevel(string gdiName)
    {
        const uint QDC_ONLY_ACTIVE_PATHS = 2;
        const int GET_SOURCE_NAME = 1, GET_SDR_WHITE_LEVEL = 11;
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return null;
            var paths = new DisplayConfigPath[np]; var modes = new DisplayConfigMode[nm];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return null;
            for (int i = 0; i < np; i++)
            {
                var name = new SourceDeviceName { Header = new DeviceInfoHeader { Type = GET_SOURCE_NAME, Size = Marshal.SizeOf<SourceDeviceName>(), AdapterId = paths[i].SourceAdapter, Id = paths[i].SourceId } };
                if (DisplayConfigGetDeviceInfo(ref name) != 0 || !string.Equals(name.GdiName, gdiName, StringComparison.OrdinalIgnoreCase)) continue;
                var white = new SdrWhiteLevelInfo { Header = new DeviceInfoHeader { Type = GET_SDR_WHITE_LEVEL, Size = Marshal.SizeOf<SdrWhiteLevelInfo>(), AdapterId = paths[i].TargetAdapter, Id = paths[i].TargetId } };
                if (DisplayConfigGetDeviceInfo(ref white) != 0 || white.SdrWhiteLevel == 0) return null;
                return white.SdrWhiteLevel / 1000f; // 1000 = 80 nits = 1.0 in scRGB
            }
        }
        catch { }
        return null;
    }

    // ---- Pictures -----------------------------------------------------------------------------------

    /// <summary>Take the newest decoded picture: a GPU copy for hardware frames, an upload for software ones.</summary>
    public void Upload(DecodedPicture p)
    {
        switch (p.Layout)
        {
            case PlaneLayout.D3D11:
            {
                var (texPtr, slice) = p.D3D11Surface;
                // Borrow the decoder's texture: add a reference for the wrapper so disposing it is balanced.
                Marshal.AddRef(texPtr);
                using var src = new ID3D11Texture2D(texPtr);
                EnsureNv12Target(p.Width, p.Height, src.Description.Format == Format.P010); // HEVC Main10: P010
                var box = new Box(0, 0, 0, p.Width & ~1, p.Height & ~1, 1);
                _ctx.CopySubresourceRegion(_nv12!, 0, 0, 0, 0, src, (uint)slice, box);
                break;
            }
            case PlaneLayout.Nv12:
                EnsurePlanes(PlaneLayout.Nv12, p.Width, p.Height);
                Write(_y!, p.Plane(0), p.Pitch(0), p.Width, p.Height);
                Write(_uv!, p.Plane(1), p.Pitch(1), p.Width / 2 * 2, p.Height / 2); // R8G8: 2 bytes per chroma pixel
                break;
            case PlaneLayout.Yuv420p:
                EnsurePlanes(PlaneLayout.Yuv420p, p.Width, p.Height);
                Write(_y!, p.Plane(0), p.Pitch(0), p.Width, p.Height);
                Write(_u!, p.Plane(1), p.Pitch(1), p.Width / 2, p.Height / 2);
                Write(_v!, p.Plane(2), p.Pitch(2), p.Width / 2, p.Height / 2);
                break;
            // 10-bit (HEVC Main10, decoded in software or copied back from the GPU): 16-bit samples, top-aligned.
            case PlaneLayout.P010:
                EnsurePlanes(PlaneLayout.P010, p.Width, p.Height);
                Write(_y!, p.Plane(0), p.Pitch(0), p.Width * 2, p.Height);
                Write(_uv!, p.Plane(1), p.Pitch(1), p.Width / 2 * 4, p.Height / 2);
                break;
            case PlaneLayout.Yuv420p16:
                EnsurePlanes(PlaneLayout.Yuv420p16, p.Width, p.Height);
                Write(_y!, p.Plane(0), p.Pitch(0), p.Width * 2, p.Height);
                Write(_u!, p.Plane(1), p.Pitch(1), p.Width / 2 * 2, p.Height / 2);
                Write(_v!, p.Plane(2), p.Pitch(2), p.Width / 2 * 2, p.Height / 2);
                break;
        }
    }

    private bool _p010Target;

    private void EnsureNv12Target(int w, int h, bool p010)
    {
        if (_layout == PlaneLayout.D3D11 && _w == w && _h == h && _p010Target == p010) return;
        ReleasePicture();
        _nv12 = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)(w & ~1), Height = (uint)(h & ~1), MipLevels = 1, ArraySize = 1, Format = p010 ? Format.P010 : Format.NV12,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        // The planes as the shader reads them: 8-bit (NV12) or 16-bit (P010), the same shader either way.
        _srvY = _device.CreateShaderResourceView(_nv12, new ShaderResourceViewDescription(_nv12, ShaderResourceViewDimension.Texture2D, p010 ? Format.R16_UNorm : Format.R8_UNorm));
        _srvUV = _device.CreateShaderResourceView(_nv12, new ShaderResourceViewDescription(_nv12, ShaderResourceViewDimension.Texture2D, p010 ? Format.R16G16_UNorm : Format.R8G8_UNorm));
        _layout = PlaneLayout.D3D11; _w = w; _h = h; _p010Target = p010;
    }

    private void EnsurePlanes(PlaneLayout layout, int w, int h)
    {
        if (_layout == layout && _w == w && _h == h) return;
        ReleasePicture();
        bool wide = layout is PlaneLayout.P010 or PlaneLayout.Yuv420p16;
        Format one = wide ? Format.R16_UNorm : Format.R8_UNorm, two = wide ? Format.R16G16_UNorm : Format.R8G8_UNorm;
        (_y, _srvY) = Plane(one, w, h);
        if (layout is PlaneLayout.Nv12 or PlaneLayout.P010) (_uv, _srvUV) = Plane(two, w / 2, h / 2);
        else { (_u, _srvU) = Plane(one, w / 2, h / 2); (_v, _srvV) = Plane(one, w / 2, h / 2); }
        _layout = layout; _w = w; _h = h;
    }

    private (ID3D11Texture2D, ID3D11ShaderResourceView) Plane(Format f, int w, int h)
    {
        var t = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = f, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic, BindFlags = BindFlags.ShaderResource, CPUAccessFlags = CpuAccessFlags.Write,
        });
        return (t, _device.CreateShaderResourceView(t));
    }

    private void Write(ID3D11Texture2D tex, byte* src, int srcPitch, int rowBytes, int rows)
    {
        var m = _ctx.Map(tex, 0, MapMode.WriteDiscard);
        byte* dst = (byte*)m.DataPointer;
        for (int y = 0; y < rows; y++) Buffer.MemoryCopy(src + (long)y * srcPitch, dst + (long)y * m.RowPitch, m.RowPitch, rowBytes);
        _ctx.Unmap(tex, 0);
    }

    // ---- Drawing ------------------------------------------------------------------------------------

    /// <summary>Draw the current picture (Fit / Fill / Stretch, clarity level 0-3) and the overlay, then present.</summary>
    public void Render(int sharpenLevel, VideoScaling scaling, IVideoOverlay? overlay, Func<IVideoOverlay, byte[]?>? overlayPixels,
        Action<byte[], int, int>? screenshot, Func<int, int, int, int, (int X, int Y, int W, int H)> fit)
    {
        SyncSize();
        _ctx.OMSetRenderTargets(_rtv!);
        _ctx.ClearRenderTargetView(_rtv!, new Color4(0, 0, 0, 1));
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetSampler(0, _sampler);

        (int X, int Y, int W, int H) videoRect = (0, 0, _outW, _outH);
        var prm = new Params
        {
            OutHdr = _hdrOut ? 1 : 0, SdrWhite = _sdrWhite, ContentHdr = HdrContent ? 1 : 0,
            Boost = HdrBoost && _hdrOut && !HdrContent ? 1 : 0, Peak = _peak,
        };
        if (!HasPicture) SetParams(prm); // the menu still needs the HDR fields
        if (HasPicture)
        {
            prm.TexelX = 1f / _w; prm.TexelY = 1f / _h;
            prm.Sharpen = Sharpen.Strength(sharpenLevel) / 16f; prm.Pad = ColorFlags;
            prm.ScaleX = 1; prm.ScaleY = 1; prm.Pad2 = Enhance && !SimpleScaling ? 1 : 0;
            prm.SetColor(ColorMatrix);
            prm.Pad4 = _p010Target && _layout == PlaneLayout.D3D11 || _layout is PlaneLayout.P010 or PlaneLayout.Yuv420p16 ? 1 : 0;
            switch (scaling)
            {
                case VideoScaling.Fill:
                {
                    // Crop the picture to the screen's shape (centred), then cover the screen.
                    var src = fit(_outW, _outH, _w, _h);
                    prm.ScaleX = src.W / (float)_w; prm.ScaleY = src.H / (float)_h;
                    prm.OffsetX = src.X / (float)_w; prm.OffsetY = src.Y / (float)_h;
                    break;
                }
                case VideoScaling.Fit:
                    videoRect = fit(_w, _h, _outW, _outH);
                    break;
            }
            // How much of the picture one screen pixel covers (more than one source pixel when shrinking).
            if (!SimpleScaling) { prm.FootX = prm.ScaleX / Math.Max(1, videoRect.W); prm.FootY = prm.ScaleY / Math.Max(1, videoRect.H); }
            SetParams(prm);
            _ctx.RSSetViewport(new Viewport(videoRect.X, videoRect.Y, videoRect.W, videoRect.H));
            _ctx.OMSetBlendState(null);
            if (_layout is PlaneLayout.Yuv420p or PlaneLayout.Yuv420p16)
            {
                _ctx.PSSetShader(_psI420);
                _ctx.PSSetShaderResources(0, [_srvY!, _srvU!, _srvV!]);
            }
            else
            {
                _ctx.PSSetShader(_psNv12);
                _ctx.PSSetShaderResources(0, [_srvY!, _srvUV!]);
            }
            _ctx.Draw(3, 0);
        }

        if (screenshot is not null) Capture(screenshot, scaling == VideoScaling.Fit ? videoRect : (0, 0, _outW, _outH));

        if (overlay is { Visible: true })
        {
            if (_ovTex is null || _ovW != overlay.Width || _ovH != overlay.Height)
            {
                _ovSrv?.Dispose(); _ovTex?.Dispose();
                _ovW = overlay.Width; _ovH = overlay.Height;
                _ovTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_ovW, Height = (uint)_ovH, MipLevels = 1, ArraySize = 1, Format = Format.R8G8B8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
                });
                _ovSrv = _device.CreateShaderResourceView(_ovTex);
                var px = overlayPixels?.Invoke(overlay) ?? null;
                if (px is not null) UploadOverlay(px);
            }
            else if (overlay.NeedsRender && overlayPixels?.Invoke(overlay) is { } px) UploadOverlay(px);
            var r = fit(overlay.Width, overlay.Height, _outW, _outH);
            _ctx.RSSetViewport(new Viewport(r.X, r.Y, r.W, r.H));
            _ctx.OMSetBlendState(_blend);
            _ctx.PSSetShader(_psOverlay);
            _ctx.PSSetShaderResources(0, [_ovSrv!]);
            _ctx.Draw(3, 0);
        }

        _swap.Present(_vsync ? 1u : 0u, _tearing ? PresentFlags.AllowTearing : PresentFlags.None);
        if (HasPicture) TrackPresent();
    }

    // ---- When frames actually reach the display ------------------------------------------------------
    // Like the Metal renderer's "On screen" line: DXGI frame statistics give the QPC time of the refresh that showed
    // a given present, on the same clock as Stopwatch. With tearing there's no refresh boundary to wait for, so the
    // figure is the time to the next scan-out DXGI reports (an upper bound for the torn part of the frame).
    private readonly Queue<(uint Count, long At)> _presents = new();
    private readonly double[] _glassMs = new double[4096];
    private long _glassCount, _statsFailures;
    private uint _lastMatched;
    private uint _lastSyncRefresh; private long _lastSyncQpc; private double _refreshSum; private long _refreshN;

    private void TrackPresent()
    {
        try
        {
            _presents.Enqueue((_swap.LastPresentCount, System.Diagnostics.Stopwatch.GetTimestamp()));
            while (_presents.Count > 32) _presents.Dequeue();
            if (_swap.GetFrameStatistics(out var st).Failure) { _statsFailures++; return; }
            if (st.PresentCount == _lastMatched) return;
            _lastMatched = st.PresentCount;
            foreach (var (count, at) in _presents)
                if (count == st.PresentCount)
                {
                    double ms = (st.SyncQPCTime - at) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    if (ms >= 0 && ms < 250) _glassMs[_glassCount++ % _glassMs.Length] = ms;
                    break;
                }
            if (_lastSyncRefresh != 0 && st.SyncRefreshCount > _lastSyncRefresh)
            {
                _refreshSum += (st.SyncQPCTime - _lastSyncQpc) * 1000.0 / System.Diagnostics.Stopwatch.Frequency / (st.SyncRefreshCount - _lastSyncRefresh);
                _refreshN++;
            }
            _lastSyncRefresh = st.SyncRefreshCount; _lastSyncQpc = st.SyncQPCTime;
        }
        catch { _statsFailures++; }
    }

    /// <summary>One line for the session log: hand-off to display, from DXGI frame statistics.</summary>
    public string PresentSummary
    {
        get
        {
            int k = (int)Math.Min(_glassCount, _glassMs.Length);
            if (k == 0) return $"On screen: no DXGI frame statistics ({_statsFailures} failed queries)";
            var v = _glassMs.Take(k).OrderBy(x => x).ToArray();
            string hz = _refreshN > 0 ? $"{1000 / (_refreshSum / _refreshN):F0} Hz" : "?";
            return $"On screen: present -> display p50 {v[k / 2]:F2} ms, p90 {v[(int)(k * 0.9)]:F2} ms, p99 {v[Math.Min(k - 1, (int)(k * 0.99))]:F2} ms " +
                   $"({k} frames sampled, display {hz}{(_tearing ? ", tearing" : "")}{(_vsync ? ", vsync" : "")})";
        }
    }

    private void UploadOverlay(byte[] rgba)
    {
        fixed (byte* p = rgba) _ctx.UpdateSubresource(_ovTex!, 0, null, (IntPtr)p, (uint)(_ovW * 4), 0);
    }

    private void SetParams(Params p)
    {
        var m = _ctx.Map(_params, 0, MapMode.WriteDiscard);
        *(Params*)m.DataPointer = p;
        _ctx.Unmap(_params, 0);
        _ctx.PSSetConstantBuffer(0, _params);
    }

    /// <summary>Read back what's been drawn so far (the picture, before the menu) as RGBA.</summary>
    private void Capture(Action<byte[], int, int> done, (int X, int Y, int W, int H) r)
    {
        r.W = Math.Min(r.W, _outW - r.X); r.H = Math.Min(r.H, _outH - r.Y);
        if (r.W <= 0 || r.H <= 0) return;
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        using var staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)r.W, Height = (uint)r.H, MipLevels = 1, ArraySize = 1, Format = BackFormat,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read,
        });
        _ctx.CopySubresourceRegion(staging, 0, 0, 0, 0, back, 0, new Box(r.X, r.Y, 0, r.X + r.W, r.Y + r.H, 1));
        var m = _ctx.Map(staging, 0, MapMode.Read);
        var px = new byte[r.W * r.H * 4];
        fixed (byte* dst = px)
        {
            if (_hdrOut)
            {
                // scRGB (FP16 linear) -> sRGB: SDR white becomes full white; brighter highlights clip.
                for (int y = 0; y < r.H; y++)
                {
                    Half* s = (Half*)((byte*)m.DataPointer + (long)y * m.RowPitch);
                    byte* d = dst + (long)y * r.W * 4;
                    for (int x = 0; x < r.W; x++, s += 4, d += 4)
                    {
                        for (int c = 0; c < 3; c++) d[c] = ToSrgb8((float)s[c] / _sdrWhite);
                        d[3] = 255;
                    }
                }
            }
            else for (int y = 0; y < r.H; y++)
            {
                byte* s = (byte*)m.DataPointer + (long)y * m.RowPitch;
                byte* d = dst + (long)y * r.W * 4;
                for (int x = 0; x < r.W; x++, s += 4, d += 4) { d[0] = s[2]; d[1] = s[1]; d[2] = s[0]; d[3] = 255; } // BGRA -> RGBA
            }
        }
        _ctx.Unmap(staging, 0);
        done(px, r.W, r.H);
    }

    private static byte ToSrgb8(float v)
    {
        v = Math.Clamp(v, 0, 1);
        float e = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
        return (byte)(e * 255 + 0.5f);
    }

    private void ReleasePicture()
    {
        foreach (var d in new IDisposable?[] { _srvY, _srvUV, _srvU, _srvV, _nv12, _y, _uv, _u, _v }) d?.Dispose();
        _srvY = _srvUV = _srvU = _srvV = null;
        _nv12 = _y = _uv = _u = _v = null;
        _layout = PlaneLayout.Unsupported;
    }

    public void Dispose()
    {
        ReleasePicture();
        foreach (var d in new IDisposable?[] { _ovSrv, _ovTex, _rtv, _params, _blend, _sampler, _psOverlay, _psI420, _psNv12, _vs, _swap })
            try { d?.Dispose(); } catch { }
        try { _ctx?.ClearState(); _ctx?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
    }
}
