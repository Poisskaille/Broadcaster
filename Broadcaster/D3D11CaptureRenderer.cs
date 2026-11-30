using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Diagnostics;
using System.Windows.Forms;
using SharpDX;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.MediaFoundation;
using D3DDevice = SharpDX.Direct3D11.Device;
using D3DBuffer = SharpDX.Direct3D11.Buffer;
using D3DResourceUsage = SharpDX.Direct3D11.ResourceUsage;
using DxgiFormat = SharpDX.DXGI.Format;

namespace Broadcaster
{
    // IMFMediaBuffer::Lock. L'interface COM évite de dépendre des surcharges
    // particulières de SharpDX sur les versions de Windows.
    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFLockedMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr data, out int maxLength, out int currentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int length);
        [PreserveSig] int SetCurrentLength(int length);
        [PreserveSig] int GetMaxLength(out int length);
    }

    /// <summary>
    /// Rendu GPU alternatif au renderer Media Foundation/EVR.
    /// SourceReader décode MJPEG si nécessaire; les samples NV12 / YUY2 sont
    /// convertis YUV -> RGB directement par un shader Direct3D11, AVANT sharpen.
    /// Le chemin EVR original reste utilisé pour les paramètres neutres.
    /// </summary>
    internal sealed class D3D11CaptureRenderer : IDisposable
    {
        private readonly MediaSource _source;
        private readonly IntPtr _hwnd;
        private readonly ColorProfile _profile;
        private readonly double _requestedSourceFps;
        private readonly bool _previewVsync;
        private readonly int _interpolationFactor;
        private bool _interpolateFrames => _interpolationFactor > 1;
        // The generation budget must follow the cadence ACTUALLY received from
        // Media Foundation, not only the nominal HDMI target chosen in the UI.
        // This is what makes a 20 FPS capture + X3 visibly differ from a 60 FPS capture.
        private double _observedSourceFps = 60.0;
        private long _lastSourceTimestamp = long.MinValue;
        private long _lastSourceArrivalTick;
        // Presentation calls are NOT proof of a distinct frame scanned out by DWM.
        // Keep the diagnostics explicit to avoid misleading frame-rate claims.
        private long _historyResets;
        private long _pacedFrameWaits;
        private double EffectiveSourceFps => Math.Max(1.0, Math.Min(240.0,
            _observedSourceFps > 1.0 ? _observedSourceFps : _requestedSourceFps));
        private bool _canGenerateFrames => _interpolateFrames && !_interpolationSuspended &&
            _monitorRefreshHz > EffectiveSourceFps * 1.001;
        private double _interpolationRemainder;
        private double _monitorRefreshHz = 60.0;
        private long _lastMonitorRefreshQueryTick;
        private D3DBuffer _interpParamsBuffer;
        private Texture2D _interpPrevious, _interpCurrent;
        private ShaderResourceView _interpPreviousSrv, _interpCurrentSrv;
        private PixelShader _interpShader, _interpCopyShader;
        private bool _hasPreviousFrame;
        private bool _interpolationSuspended;
        private int _slowInterpolationFrames;
        private long _interpolationRetryAfterTick;
        private long _lastDebugLogTick;
        private long _lastDebugReceivedSamples;
        private long _lastDebugPresentedSamples;
        private long _lastDebugGeneratedSamples;
        private int _lastExtraFramesPresented;
        private double _lastDrawMs;
        private double _lastUploadMs;
        private double _lastPipelineMs;
        private long _generatedSamples;
        public long GeneratedSamples => Interlocked.Read(ref _generatedSamples);
        // When the user requests a pixel format explicitly, SourceReader is not
        // allowed to renegotiate a different native format without an error.
        private readonly string _forcedNativeFormat;
        private readonly Action _onReady;
        private readonly Action<string> _onError;
        private Thread _thread;
        private volatile bool _running;
        private volatile int _windowWidth = 1280;
        private volatile int _windowHeight = 720;

        // Objets MF et D3D11 confinés au thread de capture.
        private SourceReader _reader;
        private D3DDevice _device;
        private SwapChain _swapChain;
        private RenderTargetView _rtv;
        // Conversion YUV/RGB sur une surface GPU intermédiaire. La netteté
        // échantillonne ensuite du RGB via le filtrage bilinéaire matériel.
        private Texture2D _convertedTexture;
        private ShaderResourceView _convertedSrv;
        private RenderTargetView _convertedRtv;
        private PixelShader _convertShader;
        // Optional post-upscale, output-resolution adaptive sharpening.
        // A separate render target ensures the sharpen kernel sees the *scaled*
        // pixels, not the original 1080p signal.
        private readonly bool _useAdaptiveSharp;
        private PixelShader _adaptiveSharpShader;
        private Texture2D _adaptiveTexture;
        private RenderTargetView _adaptiveRtv;
        private ShaderResourceView _adaptiveSrv;
        // Filtres post-traitement : facultatifs, jamais appliqués au profil par défaut.
        private PixelShader _fxaaShader;
        private PixelShader _smaaEdgeShader, _smaaWeightShader, _smaaBlendShader;
        private Texture2D _aaTexture, _edgeTexture, _weightTexture;
        private RenderTargetView _aaRtv, _edgeRtv, _weightRtv;
        private ShaderResourceView _aaSrv, _edgeSrv, _weightSrv;
        // L'anti-aliasing ne modifie ni les FPS négociés ni le flux capturé.
        private readonly bool _gpuEnhancementsEnabled;
        private readonly string _antiAliasingMode;
        private readonly int _chromaMode; // 0 standard, 1 bicubic, 2 adaptive, 3 luma-guided
        private readonly int _chromaDebugView; // 0 normal, 1 split, 2 amplified difference
        private float _chromaOffsetX = 0.5f;
        private float _chromaOffsetY = 0.5f;
        private volatile bool _lastAdaptiveSharpenActive;
        private readonly float _debandAmount; // 0..1, zéro = aucun traitement GPU supplémentaire
        // Trois surfaces d'upload évitent de réécrire une texture encore lue
        // par le GPU au moment d'une nouvelle image HDMI à 60 FPS.
        private readonly Texture2D[] _uploadTextures = new Texture2D[3];
        private readonly ShaderResourceView[] _uploadViews = new ShaderResourceView[3];
        private int _uploadIndex = -1;
        private VertexShader _vertexShader;
        private PixelShader _pixelShader;
        private SamplerState _sampler;
        private D3DBuffer _paramsBuffer;
        private byte[] _frameBuffer;
        private int _sourceWidth, _sourceHeight, _inputMode;
        private int _surfaceWidth, _surfaceHeight;
        private int _matrix, _range;
        private int _advertisedSourceStride;
        private double _displayPixelAspect = 1.0;
        private float _presentationX, _presentationY, _presentationWidth, _presentationHeight;
        private readonly bool _highQualityUpscale;
        private bool _lastUploadWasRepacked;
        private bool _flipRgbRows;
        private volatile int _measuredFpsTenths;
        public double MeasuredFps => _measuredFpsTenths / 10.0;
        // Read-only snapshot for the Debug tab. No per-frame file writes.
        public string ActiveGpuPipelineStatus
        {
            get
            {
                if (_sourceWidth <= 0) return "DirectX 11 : initialisation en cours";
                bool nv12 = _inputMode == 0 || _inputMode == 4;
                string format = _inputMode == 0 ? "NV12" : _inputMode == 4 ? "P010" :
                    _inputMode == 1 ? "YUY2" : _inputMode == 3 ? "UYVY" : "RGB32";
                string chroma = !nv12 ? "non applicable" : _chromaDebugView == 1 ? "A/B Standard / Guidé" :
                    _chromaDebugView == 2 ? "différences amplifiées ×8" :
                    _chromaMode == 3 ? "guidé par la luminance" : _chromaMode == 2 ? "adaptatif" :
                    _chromaMode == 1 ? "bicubique" : "standard";
                bool upscale = _surfaceWidth > _sourceWidth * 1.01 || _surfaceHeight > _sourceHeight * 1.01;
                return "DX11 " + format + " " + _sourceWidth + "×" + _sourceHeight +
                    " → " + _surfaceWidth + "×" + _surfaceHeight +
                    " | chroma: " + chroma +
                    " | site: " + _chromaOffsetX.ToString("0.0") + "/" + _chromaOffsetY.ToString("0.0") +
                    " | AA: " + _antiAliasingMode +
                    " | upscale: " + (upscale ? (_highQualityUpscale ? "Catmull-Rom" : "bilinéaire") : "inactif (taille native)") +
                    " | netteté adaptative: " + (_lastAdaptiveSharpenActive ? "active" : "inactive") +
                    " | interp: ×" + _interpolationFactor;
            }
        }
        // Comptage au point de réception Media Foundation, AVANT conversion GPU/Present.
        // Ne pas confondre avec le rafraîchissement du moniteur ou les FPS du jeu.
        private long _receivedSamples;
        private long _presentedSamples;
        public long ReceivedSamples => Interlocked.Read(ref _receivedSamples);
        // DXGI Present() call count, NOT actual number of unique frames scanned out.
        public long PresentedSamples => Interlocked.Read(ref _presentedSamples);

        private const string Hlsl = @"
            Texture2D<float4> Frame : register(t0);
            Texture2D<float4> Converted : register(t1);
            Texture2D<float4> Edges : register(t2);
            Texture2D<float4> Weights : register(t3);
            SamplerState LinearSample : register(s0);
            cbuffer CaptureOptions : register(b0)
            {
                float4 Dimensions; // source width,height, destination width,height
                float4 Settings;   // sharpen, input mode, matrix (709/601), range (limited/full)
                float4 PostOptions; // chroma reconstruction mode, debanding strength, upscale, adaptive sharp
                float4 ChromaCoordinates; // horizontal offset, vertical offset, diagnostic view, reserved
            };
            struct VertexOut { float4 position : SV_Position; float2 uv : TEXCOORD0; };
            VertexOut VS(uint id : SV_VertexID)
            {
                float2 uv = float2((id << 1) & 2, id & 2);
                VertexOut output;
                output.uv = uv;
                output.position = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
                return output;
            }
            float3 DecodeYuv(float3 yuv)
            {
                bool tenBit = Settings.y > 3.5; // P010 stores 10 significant bits left-aligned
                float neutral = tenBit ? (512.0/1023.0) : (128.0/255.0);
                float y = yuv.x, u = yuv.y - neutral, v = yuv.z - neutral;
                if (Settings.w < 0.5) // vidéo limitée
                {
                    y = tenBit ? (y - 64.0/1023.0)*(1023.0/876.0) :
                                 (y - 16.0/255.0)*(255.0/219.0);
                    float chromaScale = tenBit ? 1023.0/896.0 : 255.0/224.0;
                    u *= chromaScale;
                    v *= chromaScale;
                }
                if (Settings.z < 0.5) // BT.709
                    return saturate(float3(y + 1.5748*v,
                                           y - 0.187324*u - 0.468124*v,
                                           y + 1.8556*u));
                return saturate(float3(y + 1.402*v,
                                       y - 0.344136*u - 0.714136*v,
                                       y + 1.772*u)); // BT.601
            }
            // Les échantillons chroma NV12 sont en 4:2:0. Interpoler les UV
            // entre blocs évite les marches de couleur de 2x2 pixels sans
            // prétendre recréer les détails chroma perdus par la source.
            float2 Nv12Chroma(int2 c, int2 size)
            {
                c = clamp(c, int2(0,0), size/2 - 1);
                int2 uv = int2(c.x*2, size.y + c.y);
                return float2(Frame.Load(int3(uv,0)).r,
                              Frame.Load(int3(uv + int2(1,0),0)).r);
            }
            // Catmull-Rom interpolation with local clamping to prevent chroma halos.
            float4 CubicWeights(float t)
            {
                float t2 = t*t, t3 = t2*t;
                return float4(-0.5*t + t2 - 0.5*t3,
                              1.0 - 2.5*t2 + 1.5*t3,
                              0.5*t + 2.0*t2 - 1.5*t3,
                              -0.5*t2 + 0.5*t3);
            }
            float2 ChromaPosition(int2 p)
            {
                // MF_MT_VIDEO_CHROMA_SITING: 0x4 horizontally co-sited, 0x2 vertically.
                // Unknown metadata retains the historical centred interpolation.
                return (float2(p) - ChromaCoordinates.xy) * 0.5;
            }
            float2 AdvancedNv12Chroma(int2 p, int2 size)
            {
                float2 pos = ChromaPosition(p);
                int2 baseC = int2(floor(pos));
                float2 t = frac(pos);
                float2 c00 = Nv12Chroma(baseC, size);
                float2 c10 = Nv12Chroma(baseC + int2(1,0), size);
                float2 c01 = Nv12Chroma(baseC + int2(0,1), size);
                float2 c11 = Nv12Chroma(baseC + int2(1,1), size);
                float2 linearC = lerp(lerp(c00,c10,t.x),lerp(c01,c11,t.x),t.y);
                float4 wx = CubicWeights(t.x), wy = CubicWeights(t.y);
                float2 cubicC = float2(0,0);
                [unroll] for(int j=0; j<4; ++j)
                {
                    float2 rowC = float2(0,0);
                    [unroll] for(int i=0; i<4; ++i)
                    {
                        rowC += Nv12Chroma(baseC + int2(i-1,j-1), size) * wx[i];
                    }
                    cubicC += rowC * wy[j];
                }
                // Limit overshoot to the nearest 2x2 chroma samples.
                float2 lo = min(min(c00,c10),min(c01,c11));
                float2 hi = max(max(c00,c10),max(c01,c11));
                cubicC = clamp(cubicC, lo, hi);
                if(PostOptions.x > 1.5)
                {
                    float2 edge = max(abs(c00-c11),abs(c10-c01));
                    float sensitivity = max(edge.x,edge.y);
                    cubicC = lerp(cubicC,linearC,saturate((sensitivity-0.035)*10.0));
                }
                return cubicC;
            }
            // Edge-guided chroma reconstruction: source Y is full-resolution even
            // when chroma is 4:2:0. Compare Y in each 2x2 chroma block with the
            // current pixel and favor color samples on the same luminance side
            // of an edge. Clamp and blend against bilinear to avoid false colors.
            float ChromaBlockLuma(int2 c, int2 size)
            {
                int2 b = clamp(c * 2, int2(0,0), size - 2);
                return 0.25 * (
                    Frame.Load(int3(b,0)).r +
                    Frame.Load(int3(b + int2(1,0),0)).r +
                    Frame.Load(int3(b + int2(0,1),0)).r +
                    Frame.Load(int3(b + int2(1,1),0)).r);
            }
            float2 LumaGuidedNv12Chroma(int2 p, int2 size, float yCenter)
            {
                float2 pos = ChromaPosition(p);
                int2 baseC = int2(floor(pos));
                float2 t = frac(pos);
                float2 c00 = Nv12Chroma(baseC, size);
                float2 c10 = Nv12Chroma(baseC + int2(1,0), size);
                float2 c01 = Nv12Chroma(baseC + int2(0,1), size);
                float2 c11 = Nv12Chroma(baseC + int2(1,1), size);
                float4 bilinearWeights = float4((1-t.x)*(1-t.y),t.x*(1-t.y),
                                                (1-t.x)*t.y,t.x*t.y);
                float2 standard = c00*bilinearWeights.x + c10*bilinearWeights.y +
                                  c01*bilinearWeights.z + c11*bilinearWeights.w;
                float4 blockLuma = float4(
                    ChromaBlockLuma(baseC, size),
                    ChromaBlockLuma(baseC + int2(1,0), size),
                    ChromaBlockLuma(baseC + int2(0,1), size),
                    ChromaBlockLuma(baseC + int2(1,1), size));
                float4 guidedWeights = bilinearWeights / (1.0 + 26.0 * abs(blockLuma - yCenter));
                float weightSum = max(guidedWeights.x + guidedWeights.y +
                                      guidedWeights.z + guidedWeights.w, 0.00001);
                float2 guided = (c00*guidedWeights.x + c10*guidedWeights.y +
                                 c01*guidedWeights.z + c11*guidedWeights.w) / weightSum;
                // No guesswork on flat chroma areas or weak Y boundaries.
                float lumaSpread = max(max(blockLuma.x,blockLuma.y),max(blockLuma.z,blockLuma.w)) -
                                   min(min(blockLuma.x,blockLuma.y),min(blockLuma.z,blockLuma.w));
                float2 minimum = min(min(c00,c10),min(c01,c11));
                float2 maximum = max(max(c00,c10),max(c01,c11));
                float chromaContrast = max(maximum.x-minimum.x,maximum.y-minimum.y);
                float blend = 0.78 * saturate((lumaSpread-0.017)*9.0) *
                                     saturate((chromaContrast-0.010)*15.0);
                return clamp(lerp(standard, guided, blend), minimum, maximum);
            }
            float2 PackedChroma(int x, int y, int pairCount)
            {
                float4 sampleC = Frame.Load(int3(clamp(x,0,pairCount-1),y,0));
                return Settings.y < 1.5 ? sampleC.ga : sampleC.rb;
            }
            float2 AdvancedPackedChroma(int2 p, int2 size)
            {
                int pairs = size.x/2;
                float pos = (float(p.x)-ChromaCoordinates.x)*0.5;
                int baseC = (int)floor(pos);
                float t = frac(pos);
                float2 c0 = PackedChroma(baseC, p.y, pairs);
                float2 c1 = PackedChroma(baseC+1, p.y, pairs);
                float2 linearC = lerp(c0,c1,t);
                float4 w = CubicWeights(t);
                float2 cubicC = PackedChroma(baseC-1,p.y,pairs)*w.x +
                                c0*w.y + c1*w.z +
                                PackedChroma(baseC+2,p.y,pairs)*w.w;
                cubicC = clamp(cubicC, min(c0,c1), max(c0,c1));
                if(PostOptions.x > 1.5)
                {
                    float2 d = abs(c0-c1);
                    cubicC = lerp(cubicC,linearC,saturate((max(d.x,d.y)-0.035)*10.0));
                }
                return cubicC;
            }
            float3 Pixel(int2 coordinate)
            {
                int2 size = int2(Dimensions.xy);
                int2 p = clamp(coordinate, int2(0,0), size-1);
                if (Settings.y < 0.5 || Settings.y > 3.5) // NV12(R8) / P010(R16), Y puis UV
                {
                    float y = Frame.Load(int3(p,0)).r;
                    // Fast path: avoid computing the standard 2x2 neighbourhood
                    // when the user selected an advanced mode outside diagnostics.
                    if (ChromaCoordinates.z < 0.5)
                    {
                        if (PostOptions.x > 2.5)
                        {
                            float2 guided = LumaGuidedNv12Chroma(p, size, y);
                            return DecodeYuv(float3(y, guided.x, guided.y));
                        }
                        if (PostOptions.x > 0.5)
                        {
                            float2 advanced = AdvancedNv12Chroma(p, size);
                            return DecodeYuv(float3(y, advanced.x, advanced.y));
                        }
                    }
                    float2 chromaPos = ChromaPosition(p);
                    int2 baseC = int2(floor(chromaPos));
                    float2 t = frac(chromaPos);
                    float2 c00 = Nv12Chroma(baseC, size);
                    float2 c10 = Nv12Chroma(baseC + int2(1,0), size);
                    float2 c01 = Nv12Chroma(baseC + int2(0,1), size);
                    float2 c11 = Nv12Chroma(baseC + int2(1,1), size);
                    float2 uvStandard = lerp(lerp(c00,c10,t.x), lerp(c01,c11,t.x), t.y);

                    // Diagnostic: exact same decoded source, left=standard,
                    // right=luma guided. Difference view = |RGB(new)-RGB(old)| ×8.
                    if (ChromaCoordinates.z > 1.5)
                    {
                        float2 uvGuided = LumaGuidedNv12Chroma(p, size, y);
                        return saturate(8.0 * abs(
                            DecodeYuv(float3(y, uvGuided.x, uvGuided.y)) -
                            DecodeYuv(float3(y, uvStandard.x, uvStandard.y))));
                    }
                    if (ChromaCoordinates.z > 0.5)
                    {
                        if (p.x < size.x/2)
                            return DecodeYuv(float3(y, uvStandard.x, uvStandard.y));
                        float2 uvGuided = LumaGuidedNv12Chroma(p, size, y);
                        return DecodeYuv(float3(y, uvGuided.x, uvGuided.y));
                    }
                    return DecodeYuv(float3(y, uvStandard.x, uvStandard.y));
                }
                if (Settings.y < 1.5) // YUY2: Y0 U Y1 V
                {
                    float4 pair = Frame.Load(int3(p.x/2,p.y,0));
                    float2 chroma = PostOptions.x > 0.5 ? AdvancedPackedChroma(p,size) : pair.ga;
                    return DecodeYuv(float3((p.x & 1) == 0 ? pair.r : pair.b, chroma.x, chroma.y));
                }
                if (Settings.y < 2.5) // RGB32/BGRA déjà décodé par MF
                    return Frame.Load(int3(p,0)).rgb;
                if (Settings.y < 3.5) // UYVY: U Y0 V Y1
                {
                    float4 pair = Frame.Load(int3(p.x/2,p.y,0));
                    float2 chroma = PostOptions.x > 0.5 ? AdvancedPackedChroma(p,size) : pair.rb;
                    return DecodeYuv(float3((p.x & 1) == 0 ? pair.g : pair.a, chroma.x, chroma.y));
                }
                return float3(0,0,0);
            }
            // Debanding belongs at SOURCE resolution, before FXAA/SMAA and
            // scaling; post-upscale debanding can mix mismatched texel footprints.
            // Optional: only active when the user explicitly enables debanding.
            float3 DebandNative(int2 p, float3 c)
            {
                float3 l = Pixel(p + int2(-2, 0));
                float3 r = Pixel(p + int2( 2, 0));
                float3 t = Pixel(p + int2( 0,-2));
                float3 b = Pixel(p + int2( 0, 2));
                float3 d = max(max(abs(c-l), abs(c-r)), max(abs(c-t), abs(c-b)));
                float edge = max(max(d.r,d.g),d.b);
                float threshold = lerp(3.0/255.0,14.0/255.0,PostOptions.y);
                float flatWeight = saturate((threshold-edge)/max(threshold*0.65,0.00001));
                c = lerp(c,(c*2+l+r+t+b)/6.0,flatWeight*PostOptions.y*0.80);
                float noise = frac(52.9829189*frac(dot(float2(p),float2(0.06711056,0.00583715))));
                c += (noise-0.5)*(0.85/255.0)*PostOptions.y;
                return saturate(c);
            }
            float4 ConvertPS(VertexOut input) : SV_Target
            {
                int2 p = clamp(int2(input.uv * Dimensions.xy), int2(0,0), int2(Dimensions.xy)-1);
                float3 c = Pixel(p);
                if (PostOptions.y > 0.001)
                    c = DebandNative(p, c);
                return float4(c, 1);
            }
            // Detail-preserving Catmull-Rom upscale. Use only when the image is
            // enlarged and the optional quality filter is enabled; clamp negative
            // cubic lobes to nearby samples so text edges do not acquire halos.
            float3 UpscaleCatmullRom(float2 uv)
            {
                float2 position = uv * Dimensions.xy - 0.5;
                float2 cell = floor(position);
                float2 t = frac(position);
                float4 wx = CubicWeights(t.x);
                float4 wy = CubicWeights(t.y);
                float3 sum = float3(0,0,0);
                [unroll] for (int j = 0; j < 4; ++j)
                {
                    [unroll] for (int i = 0; i < 4; ++i)
                    {
                        float2 sampleUv = (cell + float2(i-1, j-1) + 0.5) / Dimensions.xy;
                        sum += Converted.SampleLevel(LinearSample, sampleUv, 0).rgb * wx[i] * wy[j];
                    }
                }
                float3 a = Converted.SampleLevel(LinearSample, (cell + float2(0.5,0.5)) / Dimensions.xy, 0).rgb;
                float3 b = Converted.SampleLevel(LinearSample, (cell + float2(1.5,0.5)) / Dimensions.xy, 0).rgb;
                float3 c = Converted.SampleLevel(LinearSample, (cell + float2(0.5,1.5)) / Dimensions.xy, 0).rgb;
                float3 d = Converted.SampleLevel(LinearSample, (cell + float2(1.5,1.5)) / Dimensions.xy, 0).rgb;
                return clamp(sum, min(min(a,b),min(c,d)), max(max(a,b),max(c,d)));
            }
            float4 PS(VertexOut input) : SV_Target
            {
                float2 texel = 1.0 / Dimensions.xy;
                float3 c = PostOptions.z > 0.5 ? UpscaleCatmullRom(input.uv) :
                    Converted.Sample(LinearSample, input.uv).rgb;
                // Postprocess order is native chroma/YUV decode + debanding,
                // optional native AA, output upscaling, sharpening, interpolation.
                if (abs(Settings.x) > 0.001)
                {
                    float3 surround = (Converted.Sample(LinearSample, input.uv + float2(texel.x,0)).rgb +
                                       Converted.Sample(LinearSample, input.uv - float2(texel.x,0)).rgb +
                                       Converted.Sample(LinearSample, input.uv + float2(0,texel.y)).rgb +
                                       Converted.Sample(LinearSample, input.uv - float2(0,texel.y)).rgb) * 0.25;
                    if (Settings.x < 0.0)
                        c = lerp(c, surround, saturate(-Settings.x));
                    else
                        c = saturate(c + clamp(c-surround,-0.18,0.18)*Settings.x);
                }
                if (ChromaCoordinates.z > 0.5 && ChromaCoordinates.z < 1.5 && PostOptions.w < 0.001 &&
                    abs(input.uv.x-0.5) < 1.5/Dimensions.z)
                    c = float3(1.0,1.0,0.0); // yellow divider, only in split diagnostic
                return float4(c,1);
            }
            // Contrast-adaptive 5-tap output-resolution sharpener, conceptually
            // similar to RCAS. Not an exact AMD FidelityFX implementation.
            Texture2D<float4> Upscaled : register(t6);
            float4 AdaptiveSharpenPS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                float2 p = 1.0 / Dimensions.zw;
                float3 c = Upscaled.SampleLevel(LinearSample, uv, 0).rgb;
                float3 n = Upscaled.SampleLevel(LinearSample, uv - float2(0,p.y), 0).rgb;
                float3 s = Upscaled.SampleLevel(LinearSample, uv + float2(0,p.y), 0).rgb;
                float3 e = Upscaled.SampleLevel(LinearSample, uv + float2(p.x,0), 0).rgb;
                float3 w = Upscaled.SampleLevel(LinearSample, uv - float2(p.x,0), 0).rgb;
                float3 mn = min(c,min(min(n,s),min(e,w)));
                float3 mx = max(c,max(max(n,s),max(e,w)));
                float localRange = max(max(mx.r-mn.r,mx.g-mn.g),mx.b-mn.b);
                float localLight = dot(c,float3(0.2126,0.7152,0.0722));
                float noiseLimit = smoothstep(0.008,0.040,localRange);
                float edgeLimit = 1.0 - 0.50*saturate((localRange-0.22)*2.5);
                float gain = PostOptions.w * noiseLimit * edgeLimit;
                float3 candidate = c + gain * (4.0*c - n-s-e-w);
                // Prevent ringing/bright and dark halos on high-contrast UI edges.
                float3 tolerance = 0.015 + 0.012 * abs(localLight - 0.5);
                float3 sharpened = saturate(clamp(candidate,mn-tolerance,mx+tolerance));
                if (ChromaCoordinates.z > 0.5 && ChromaCoordinates.z < 1.5 &&
                    abs(input.uv.x-0.5) < 1.5/Dimensions.z)
                    sharpened = float3(1.0,1.0,0.0);
                return float4(sharpened,1);
            }";

        // FXAA: filtre directionnel inspiré de FXAA 3.x (luma 3x3 + gradient).
        // SMAA: variante spatiale morphologique à 3 passes (détection des bords,
        // recherche/poids locaux, fusion), sans les LUT Area/Search du SMAA de référence.
        // Aucun historique d'images n'est utilisé : latence limitée à la trame actuelle.
        // Experimental spatial block-matching interpolation. Not an AI or optical-flow SDK.
        // Work entirely in RGB GPU textures; uncertain motion falls back to a blend.
        private const string InterpolationHlsl = @"
            Texture2D<float4> EarlierFrame : register(t4);
            Texture2D<float4> LaterFrame : register(t5);
            cbuffer InterpOptions : register(b1) { float4 InterpSettings; };
            float LumaInterp(float3 c) { return dot(c, float3(0.2126,0.7152,0.0722)); }
            // The previous image does not depend on the 25 candidate vectors.
            // Sample its five-tap luma patch once per output pixel, not 25 times.
            float MotionPatchError(float2 uvNext, float2 pixel,
                                   float3 previousColor, float4 previousNeighbors,
                                   float previousLuma)
            {
                float3 n0 = LaterFrame.SampleLevel(LinearSample, uvNext, 0).rgb;
                float3 n1 = LaterFrame.SampleLevel(LinearSample, uvNext + float2(pixel.x, 0), 0).rgb;
                float3 n2 = LaterFrame.SampleLevel(LinearSample, uvNext - float2(pixel.x, 0), 0).rgb;
                float3 n3 = LaterFrame.SampleLevel(LinearSample, uvNext + float2(0, pixel.y), 0).rgb;
                float3 n4 = LaterFrame.SampleLevel(LinearSample, uvNext - float2(0, pixel.y), 0).rgb;
                float e = abs(previousLuma - LumaInterp(n0));
                e += 0.45 * abs(previousNeighbors.x - LumaInterp(n1));
                e += 0.45 * abs(previousNeighbors.y - LumaInterp(n2));
                e += 0.45 * abs(previousNeighbors.z - LumaInterp(n3));
                e += 0.45 * abs(previousNeighbors.w - LumaInterp(n4));
                e += 0.20 * length(previousColor - n0);
                return e;
            }
            float4 IntermediatePS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                float2 pixel = 1.0 / Dimensions.zw;
                float3 prev = EarlierFrame.SampleLevel(LinearSample, uv, 0).rgb;
                float3 next = LaterFrame.SampleLevel(LinearSample, uv, 0).rgb;
                float t = saturate(InterpSettings.x);
                float3 baseBlend = lerp(prev, next, t);
                // No searching or synthetic motion in still/duplicate pixels.
                float3 sourceDifference = abs(prev - next);
                if (max(sourceDifference.r, max(sourceDifference.g, sourceDifference.b)) < (1.5 / 255.0))
                    return float4(next, 1);
                float4 neighbors = float4(
                    LumaInterp(EarlierFrame.SampleLevel(LinearSample, uv + float2(pixel.x, 0), 0).rgb),
                    LumaInterp(EarlierFrame.SampleLevel(LinearSample, uv - float2(pixel.x, 0), 0).rgb),
                    LumaInterp(EarlierFrame.SampleLevel(LinearSample, uv + float2(0, pixel.y), 0).rgb),
                    LumaInterp(EarlierFrame.SampleLevel(LinearSample, uv - float2(0, pixel.y), 0).rgb));
                float sourceLuma = LumaInterp(prev);
                float best = 1000.0;
                float2 motion = float2(0, 0);
                [unroll] for (int y = -2; y <= 2; ++y)
                {
                    [unroll] for (int x = -2; x <= 2; ++x)
                    {
                        float2 v = float2(x, y) * pixel;
                        float err = MotionPatchError(uv + v, pixel, prev, neighbors, sourceLuma);
                        err += 0.035 * (abs((float)x) + abs((float)y));
                        if (err < best)
                        {
                            best = err;
                            motion = v;
                        }
                    }
                }
                float3 warpedPrev = EarlierFrame.SampleLevel(LinearSample, uv - motion * t, 0).rgb;
                float3 warpedNext = LaterFrame.SampleLevel(LinearSample, uv + motion * (1.0 - t), 0).rgb;
                float3 motionBlend = lerp(warpedPrev, warpedNext, t);
                float disagreement = length(warpedPrev - warpedNext);
                float temporalDelta = abs(LumaInterp(prev) - LumaInterp(next));
                float confidence = saturate((0.28 - best) * 3.8);
                confidence *= saturate(1.0 - disagreement * 1.35);
                confidence *= saturate(1.0 - temporalDelta * 0.65 + 0.25);
                float3 result = lerp(baseBlend, motionBlend, confidence);
                return float4(saturate(result), 1);
            }
            float4 CopyCurrentPS(VertexOut input) : SV_Target
            {
                return LaterFrame.SampleLevel(LinearSample, input.uv, 0);
            }";

        private const string AntiAliasingHlsl = @"
            float LumaAA(float3 v) { return dot(v, float3(0.299, 0.587, 0.114)); }
            float3 SampleRgbAA(float2 uv) { return Converted.SampleLevel(LinearSample, uv, 0).rgb; }
            float4 FxaaPS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                float2 px = 1.0 / Dimensions.xy;
                float3 rgbM = SampleRgbAA(uv);
                float3 rgbNW = SampleRgbAA(uv + px * float2(-1, -1));
                float3 rgbNE = SampleRgbAA(uv + px * float2( 1, -1));
                float3 rgbSW = SampleRgbAA(uv + px * float2(-1,  1));
                float3 rgbSE = SampleRgbAA(uv + px * float2( 1,  1));
                float lumaM = LumaAA(rgbM);
                float lumaNW = LumaAA(rgbNW);
                float lumaNE = LumaAA(rgbNE);
                float lumaSW = LumaAA(rgbSW);
                float lumaSE = LumaAA(rgbSE);
                float lumaMin = min(lumaM, min(min(lumaNW, lumaNE), min(lumaSW, lumaSE)));
                float lumaMax = max(lumaM, max(max(lumaNW, lumaNE), max(lumaSW, lumaSE)));
                if (lumaMax - lumaMin < max(0.0312, 0.125 * lumaMax))
                    return float4(rgbM, 1);
                float2 dir;
                dir.x = -((lumaNW + lumaNE) - (lumaSW + lumaSE));
                dir.y = ((lumaNW + lumaSW) - (lumaNE + lumaSE));
                float dirReduce = max((lumaNW + lumaNE + lumaSW + lumaSE) * (0.25 * 0.0312), 1.0/128.0);
                float rcpDirMin = 1.0 / (min(abs(dir.x), abs(dir.y)) + dirReduce);
                dir = clamp(dir * rcpDirMin, -8.0, 8.0) * px;
                float3 a = 0.5 * (SampleRgbAA(uv + dir * (-1.0/6.0)) +
                                   SampleRgbAA(uv + dir * ( 1.0/6.0)));
                float3 b = a * 0.5 + 0.25 * (SampleRgbAA(uv + dir * (-0.5)) +
                                             SampleRgbAA(uv + dir * ( 0.5)));
                float lumaB = LumaAA(b);
                return float4((lumaB < lumaMin || lumaB > lumaMax) ? a : b, 1);
            }
            // 1. Détection local-contraste de deux orientations.
            float4 SmaaEdgePS(VertexOut input) : SV_Target
            {
                float2 px = 1.0 / Dimensions.xy;
                float2 uv = input.uv;
                float c = LumaAA(SampleRgbAA(uv));
                float l = LumaAA(SampleRgbAA(uv - float2(px.x, 0)));
                float t = LumaAA(SampleRgbAA(uv - float2(0, px.y)));
                float r = LumaAA(SampleRgbAA(uv + float2(px.x, 0)));
                float b = LumaAA(SampleRgbAA(uv + float2(0, px.y)));
                float2 delta = abs(float2(c-l, c-t));
                float local = max(max(delta.x, delta.y), max(abs(c-r), abs(c-b)));
                float2 edges = step(float2(0.075, 0.075), delta);
                edges *= step(float2(local * 0.5, local * 0.5), delta);
                return float4(edges, 0, 1);
            }
            float2 SampleEdgeAA(float2 uv)
            {
                return Edges.SampleLevel(LinearSample, uv, 0).rg;
            }
            // 2. Recherche spatiale des extrémités du contour ; une longue ligne
            // droite reste préservée et les transitions en escalier sont lissées.
            float4 SmaaWeightPS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                float2 px = 1.0 / Dimensions.xy;
                float2 e = SampleEdgeAA(uv);
                float right = SampleEdgeAA(uv + float2(px.x, 0)).r;
                float down = SampleEdgeAA(uv + float2(0, px.y)).g;
                float vertical = max(e.r, right);
                float horizontal = max(e.g, down);
                if (vertical < 0.3 && horizontal < 0.3) return float4(0,0,0,0);
                float vUp = 0, vDown = 0, hLeft = 0, hRight = 0;
                // Première optimisation : les lignes droites continues ne sont
                // pas des marches et ne nécessitent pas de filtrage.
                float2 prevV = SampleEdgeAA(uv + float2(0, -px.y));
                float2 nextV = SampleEdgeAA(uv + float2(0, px.y));
                float2 prevH = SampleEdgeAA(uv + float2(-px.x, 0));
                float2 nextH = SampleEdgeAA(uv + float2(px.x, 0));
                if (vertical > 0.5 && horizontal < 0.3 && prevV.r > 0.5 && nextV.r > 0.5)
                    return float4(0,0,0,0);
                if (horizontal > 0.5 && vertical < 0.3 && prevH.g > 0.5 && nextH.g > 0.5)
                    return float4(0,0,0,0);

                // Recherche bornée avec arrêt précoce : pas de lecture sur
                // les 8 texels si le contour s'interrompt dès le voisin proche.
                [loop] for (int i = 1; i <= 8; ++i)
                {
                    if (SampleEdgeAA(uv + float2(0, -i * px.y)).r < 0.45) break;
                    vUp += 1;
                }
                [loop] for (int i = 1; i <= 8; ++i)
                {
                    if (SampleEdgeAA(uv + float2(0, i * px.y)).r < 0.45) break;
                    vDown += 1;
                }
                [loop] for (int i = 1; i <= 8; ++i)
                {
                    if (SampleEdgeAA(uv + float2(-i * px.x, 0)).g < 0.45) break;
                    hLeft += 1;
                }
                [loop] for (int i = 1; i <= 8; ++i)
                {
                    if (SampleEdgeAA(uv + float2(i * px.x, 0)).g < 0.45) break;
                    hRight += 1;
                }
                float shapeV = saturate((abs(vUp-vDown) + 1) / (vUp+vDown+2));
                float shapeH = saturate((abs(hLeft-hRight) + 1) / (hLeft+hRight+2));
                float wV = vertical * (0.26 * shapeV);
                float wH = horizontal * (0.26 * shapeH);
                // RGBA = mélange gauche, droite, haut, bas.
                return float4(wV * e.r, wV * right, wH * e.g, wH * down);
            }
            // 3. Fusion morphologique des voisins seulement aux zones détectées.
            float4 SmaaBlendPS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                float2 px = 1.0 / Dimensions.xy;
                float3 center = SampleRgbAA(uv);
                float4 w = Weights.SampleLevel(LinearSample, uv, 0);
                float total = dot(w, float4(1,1,1,1));
                if (total < 0.001) return float4(center, 1);
                float3 mixColor = center * max(0.0, 1.0-total);
                mixColor += SampleRgbAA(uv - float2(px.x, 0)) * w.x;
                mixColor += SampleRgbAA(uv + float2(px.x, 0)) * w.y;
                mixColor += SampleRgbAA(uv - float2(0, px.y)) * w.z;
                mixColor += SampleRgbAA(uv + float2(0, px.y)) * w.w;
                return float4(saturate(mixColor),1);
            }";

        public D3D11CaptureRenderer(MediaSource source, IntPtr hwnd, ColorProfile profile, double sourceFps, bool previewVsync, int interpolationFactor, int chromaDebugView,
            Action onReady, Action<string> onError)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _hwnd = hwnd;
            _profile = profile ?? throw new ArgumentNullException(nameof(profile));
            _forcedNativeFormat = string.IsNullOrWhiteSpace(profile.SourceFormat) ||
                string.Equals(profile.SourceFormat, "Auto", StringComparison.OrdinalIgnoreCase)
                ? null : profile.SourceFormat.Trim();
            _chromaDebugView = Math.Max(0, Math.Min(2, chromaDebugView));
            // An A/B measurement must isolate chroma reconstruction from other
            // filters, without modifying the user's saved profile.
            _gpuEnhancementsEnabled = profile.GpuEnhancementsEnabled && _chromaDebugView == 0;
            _highQualityUpscale = _gpuEnhancementsEnabled &&
                !string.Equals(profile.UpscalingFilter, "Bilinear", StringComparison.OrdinalIgnoreCase);
            _useAdaptiveSharp = _gpuEnhancementsEnabled &&
                string.Equals(profile.UpscalingFilter, "AdaptiveSharp", StringComparison.OrdinalIgnoreCase);
            _antiAliasingMode = !_gpuEnhancementsEnabled ? "Off" :
                string.Equals(profile.AntiAliasingMode, "FXAA", StringComparison.OrdinalIgnoreCase) ? "FXAA" :
                string.Equals(profile.AntiAliasingMode, "SMAA", StringComparison.OrdinalIgnoreCase) ? "SMAA" : "Off";
            _chromaMode = !_gpuEnhancementsEnabled ? 0 :
                string.Equals(profile.ChromaUpsamplingMode, "Bicubic", StringComparison.OrdinalIgnoreCase) ? 1 :
                string.Equals(profile.ChromaUpsamplingMode, "Adaptive", StringComparison.OrdinalIgnoreCase) ? 2 :
                string.Equals(profile.ChromaUpsamplingMode, "LumaGuided", StringComparison.OrdinalIgnoreCase) ? 3 : 0;
            _debandAmount = _gpuEnhancementsEnabled && profile.DebandEnabled ?
                Math.Max(0, Math.Min(100, profile.DebandStrength)) / 100f : 0f;
            _requestedSourceFps = sourceFps > 0 && sourceFps <= 1000 ? sourceFps : 60.0;
            _observedSourceFps = _requestedSourceFps; // avoid wrong 60 FPS assumption for 20/25/30 FPS modes
            _previewVsync = previewVsync;
            _interpolationFactor = Math.Max(1, Math.Min(5, interpolationFactor));
            _onReady = onReady;
            _onError = onError;
        }

        public void Start()
        {
            if (_thread != null) throw new InvalidOperationException(Localization.T("Capture GPU déjà démarrée."));
            _running = true;
            _thread = new Thread(Run) { IsBackground = true, Name = "MF-D3D11-Video" };
            _thread.Start();
        }

        public void Resize(int width, int height)
        {
            if (width > 0) _windowWidth = width;
            if (height > 0) _windowHeight = height;
        }

        private void Run()
        {
            try
            {
                OpenMediaReader();
                CreateGraphics();
                FrameGenerationDebugLog.Log(DebugLogFlags.CaptureSession,
                    "GPU pipeline: native chroma reconstruction=" + _chromaMode +
                    ", chromaDiagnostic=" + _chromaDebugView +
                    " -> YUV/RGB -> native debanding=" + _debandAmount.ToString("0.00") +
                    " -> AA=" + _antiAliasingMode + " -> upscale=" +
                    (_highQualityUpscale ? "Catmull-Rom" : "Bilinear") +
                    " -> adaptiveSharp=" + _useAdaptiveSharp +
                    " -> interpolation=X" + _interpolationFactor);
                if (!_running) return;
                _onReady?.Invoke();
                FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration, Localization.F("Renderer ready: selectedSourceFps={0:0.00}, monitorHz={1:0.00}, interpolation=X{2}, vsync={3}",
                    _requestedSourceFps, _monitorRefreshHz, _interpolationFactor, _previewVsync ? 1 : 0));
                var fpsClock = System.Diagnostics.Stopwatch.StartNew();
                int framesInWindow = 0;

                while (_running)
                {
                    int actualStream;
                    SourceReaderFlags flags;
                    long timestamp;
                    using (var sample = _reader.ReadSample(SourceReaderIndex.FirstVideoStream,
                        SourceReaderControlFlags.None, out actualStream, out flags, out timestamp))
                    {
                        if (!_running) break;
                        // Media Foundation peut signaler une erreur ou la fin du flux
                        // sans lever d'exception. Une boucle de samples nuls bloquerait
                        // sinon indéfiniment le retour à Auto.
                        int sampleFlags = (int)flags;
                        if ((sampleFlags & 0x1) != 0) // MF_SOURCE_READERF_ERROR
                            throw new InvalidOperationException(Localization.T("Le pilote a signalé une erreur de lecture du flux vidéo."));
                        if ((sampleFlags & 0x2) != 0) // MF_SOURCE_READERF_ENDOFSTREAM
                            throw new InvalidOperationException(Localization.T("Le flux vidéo s'est terminé pendant la capture."));
                        // The source is allowed to renegotiate a video type while
                        // streaming. Never interpret a new resolution/packing as the
                        // old format: it could corrupt colors or read beyond rows.
                        if ((sampleFlags & 0x30) != 0) // NATIVE / CURRENT MEDIATYPECHANGED
                            ValidateDynamicMediaType(sampleFlags);
                        if (sample == null)
                        {
                            if (_forcedNativeFormat != null && fpsClock.Elapsed.TotalSeconds > 8 &&
                                Interlocked.Read(ref _receivedSamples) == 0)
                                throw new InvalidOperationException(Localization.T("Aucune image reçue avec le format manuel sélectionné."));
                            Thread.Sleep(2);
                            continue;
                        }
                        Interlocked.Increment(ref _receivedSamples);
                        UpdateObservedCadence(timestamp);
                        RetryInterpolationIfReady();
                        ResizeSwapChainIfNecessary();
                        if (_interpolateFrames) RefreshMonitorRate();
                        long uploadStart = Stopwatch.GetTimestamp();
                        UploadSample(sample);
                        long drawStart = Stopwatch.GetTimestamp();
                        int displayed = Draw();
                        long drawEnd = Stopwatch.GetTimestamp();
                        const double msPerSecond = 1000.0;
                        _lastUploadMs = (drawStart - uploadStart) * msPerSecond / Stopwatch.Frequency;
                        _lastDrawMs = (drawEnd - drawStart) * msPerSecond / Stopwatch.Frequency;
                        _lastPipelineMs = (drawEnd - uploadStart) * msPerSecond / Stopwatch.Frequency;
                        Interlocked.Add(ref _presentedSamples, displayed);
                        if (_interpolateFrames && displayed > 1)
                        {
                            // Include the upload in the budget: the HDMI reader is blocked
                            // by both operations. Allow some VSync/timer jitter.
                            if (_lastPipelineMs > 1200.0 / EffectiveSourceFps)
                                _slowInterpolationFrames++;
                            else
                                _slowInterpolationFrames = Math.Max(0, _slowInterpolationFrames - 1);
                            if (_slowInterpolationFrames >= 3)
                                SuspendInterpolation(Localization.F("Interpolation temporarily suspended: pipelineMs={0:0.00} sourceFps={1:0.00} monitorHz={2:0.00}", _lastPipelineMs, EffectiveSourceFps, _monitorRefreshHz));
                        }
                        framesInWindow++;
                        if (fpsClock.ElapsedMilliseconds >= 2000)
                        {
                            _measuredFpsTenths = (int)Math.Round(
                                framesInWindow * 10000.0 / fpsClock.ElapsedMilliseconds);
                            LogDebugSnapshot();
                            framesInWindow = 0;
                            fpsClock.Restart();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running)
                    _onError?.Invoke(Localization.F("Capture DirectX 11 : {0}", ex.Message));
            }
            finally
            {
                DisposeGraphics();
                _reader?.Dispose();
                _reader = null;
            }
        }

        private void OpenMediaReader()
        {
            using (var attrs = new MediaAttributes(2))
            {
                // Do not insert Media Foundation's optional software video processor:
                // Direct3D11 already handles YUV conversion and scaling. Compressed
                // MJPEG/H264/HEVC streams still use the SourceReader's decoder MFT.
                attrs.Set(SourceReaderAttributeKeys.EnableVideoProcessing, 0);
                _reader = new SourceReader(_source, attrs);
            }

            using (var native = _reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                ulong packed = (ulong)native.Get(MediaTypeAttributeKeys.FrameSize);
                _sourceWidth = (int)(packed >> 32);
                _sourceHeight = (int)(packed & 0xFFFFFFFF);
                if (_sourceWidth <= 0 || _sourceHeight <= 0 ||
                    _sourceWidth > 16384 || _sourceHeight > 16384)
                    throw new InvalidOperationException(Localization.T("Dimensions HDMI invalides ou trop grandes pour D3D11."));

                var nativeSubtype = native.Get<Guid>(MediaTypeAttributeKeys.Subtype);
                string nativeFormat = CaptureSession.NameOfFormat(nativeSubtype);
                if (_forcedNativeFormat != null &&
                    !string.Equals(nativeFormat, _forcedNativeFormat, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(Localization.F(
                        "Le pilote a remplacé le format demandé {0} par {1}.",
                        _forcedNativeFormat, nativeFormat));
                // Les formats non compressés passent sans conversion logicielle.
                if (nativeSubtype == MediaEngine.VideoNv12 || nativeSubtype == MediaEngine.VideoYuy2 ||
                    nativeSubtype == MediaEngine.VideoUyvy || nativeSubtype == MediaEngine.VideoRgb32 ||
                    nativeSubtype == MediaEngine.VideoP010)
                {
                    _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, native);
                }
                else
                {
                    // MJPEG : décompression Media Foundation en format non compressé.
                    // Les autres formats vidéo peuvent également passer par cette voie.
                    Exception last = null;
                    foreach (Guid type in new[] { MediaEngine.VideoNv12, MediaEngine.VideoYuy2,
                        MediaEngine.VideoUyvy, MediaEngine.VideoRgb32 })
                    {
                        try
                        {
                            using (var output = new MediaType())
                            {
                                output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
                                output.Set(MediaTypeAttributeKeys.Subtype, type);
                                output.Set(MediaTypeAttributeKeys.FrameSize, (long)packed);
                                _reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, output);
                            }
                            last = null;
                            break;
                        }
                        catch (Exception ex) { last = ex; }
                    }
                    if (last != null)
                        throw new InvalidOperationException(Localization.T("Aucun décodeur Media Foundation compatible NV12/YUY2/UYVY/RGB32 pour ce flux."), last);
                }
            }

            using (var output = _reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                var subtype = output.Get<Guid>(MediaTypeAttributeKeys.Subtype);
                _inputMode = InputModeForSubtype(subtype);
                if (_inputMode == -1)
                    throw new NotSupportedException(Localization.F("Format de sortie non pris en charge par le shader : {0}", subtype));
                if ((_inputMode == 0 || _inputMode == 1 || _inputMode == 3 || _inputMode == 4) &&
                    ((_sourceWidth & 1) != 0 || (_sourceHeight & 1) != 0))
                    throw new InvalidOperationException(Localization.T("Le format YUV sélectionné nécessite une résolution paire."));

                ulong outputPacked = (ulong)output.Get(MediaTypeAttributeKeys.FrameSize);
                if ((int)(outputPacked >> 32) != _sourceWidth ||
                    (int)(outputPacked & 0xFFFFFFFF) != _sourceHeight)
                    throw new InvalidOperationException(Localization.T(
                        "La sortie du décodeur ne correspond pas à la résolution de capture sélectionnée."));
                UpdateOutputColorInformation(output);
            }
        }

        private void ValidateDynamicMediaType(int flags)
        {
            using (var output = _reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                ulong packed = (ulong)output.Get(MediaTypeAttributeKeys.FrameSize);
                int width = (int)(packed >> 32);
                int height = (int)(packed & 0xFFFFFFFF);
                Guid subtype = output.Get<Guid>(MediaTypeAttributeKeys.Subtype);
                int mode = InputModeForSubtype(subtype);
                FrameGenerationDebugLog.Log(DebugLogFlags.CaptureSession,
                    "Media Foundation format event flags=0x" + flags.ToString("X") +
                    ", current=" + width + "x" + height + " " + CaptureSession.NameOfFormat(subtype));
                if (width != _sourceWidth || height != _sourceHeight || mode != _inputMode)
                    throw new InvalidOperationException(Localization.T(
                        "Le format vidéo a changé pendant la capture. Relance la capture pour reconfigurer les textures DirectX."));
                UpdateOutputColorInformation(output);
                InvalidateInterpolationHistory();
            }
        }

        private static int InputModeForSubtype(Guid subtype)
        {
            return subtype == MediaEngine.VideoNv12 ? 0 :
                   subtype == MediaEngine.VideoYuy2 ? 1 :
                   subtype == MediaEngine.VideoRgb32 ? 2 :
                   subtype == MediaEngine.VideoUyvy ? 3 :
                   subtype == MediaEngine.VideoP010 ? 4 : -1;
        }

        private void UpdateOutputColorInformation(MediaType output)
        {
            bool matrixKnown = NativeVideoMetadata.TryGetUInt32(output, NativeVideoMetadata.Matrix, out uint driverMatrix);
            bool rangeKnown = NativeVideoMetadata.TryGetUInt32(output, NativeVideoMetadata.Range, out uint driverRange);
            bool strideKnown = NativeVideoMetadata.TryGetUInt32(output, NativeVideoMetadata.Stride, out uint driverStride);
            bool sitingKnown = NativeVideoMetadata.TryGetUInt32(output, NativeVideoMetadata.ChromaSiting, out uint driverSiting);

            // MFVideoTransferMatrix: BT709=1, BT601=2.
            _matrix = _profile.YuvMatrix == "BT.601" ? 1 :
                _profile.YuvMatrix == "BT.709" ? 0 :
                (matrixKnown && driverMatrix == 1 ? 0 :
                 matrixKnown && driverMatrix == 2 ? 1 : (_sourceWidth >= 1280 ? 0 : 1));
            // MFNominalRange: full=1, limited=2; unknown must not be forced full.
            _range = _profile.YuvRange == "Full" ? 1 :
                _profile.YuvRange == "Limited" ? 0 :
                (rangeKnown && driverRange == 1 ? 1 : 0);
            // MFVideoChromaSubsampling bitmask, documented by Microsoft:
            // 0x4 = Horizontally_Cosited, 0x2 = Vertically_Cosited.
            // Unknown stays centred; prevents arbitrary shifts on UVC devices.
            _chromaOffsetX = sitingKnown && (driverSiting & 0x4) != 0 ? 0f : 0.5f;
            _chromaOffsetY = sitingKnown && (driverSiting & 0x2) != 0 ? 0f : 0.5f;
            _advertisedSourceStride = strideKnown ? unchecked((int)driverStride) : 0;
            _flipRgbRows = _inputMode == 2 && _advertisedSourceStride < 0;
            try
            {
                ulong par = (ulong)output.Get(MediaTypeAttributeKeys.PixelAspectRatio);
                uint num = (uint)(par >> 32), den = (uint)par;
                if (num > 0 && den > 0 && (double)num / den >= 0.1 && (double)num / den <= 10)
                    _displayPixelAspect = (double)num / den;
            }
            catch { _displayPixelAspect = 1.0; }
            FrameGenerationDebugLog.Log(DebugLogFlags.CaptureSession,
                "YUV metadata: driverMatrix=" + (matrixKnown ? driverMatrix.ToString() : "unknown") +
                ", driverRange=" + (rangeKnown ? driverRange.ToString() : "unknown") +
                ", chromaSiting=" + (sitingKnown ? driverSiting.ToString() : "unknown") +
                ", appliedChromaOffset=" + _chromaOffsetX + "/" + _chromaOffsetY +
                ", stride=" + _advertisedSourceStride +
                ", PAR=" + _displayPixelAspect.ToString("0.####") +
                ", appliedMatrix=" + (_matrix == 0 ? "BT.709" : "BT.601") +
                ", appliedRange=" + (_range == 1 ? "Full" : "Limited"));
        }

        private void SetPresentationViewport(SharpDX.Direct3D11.DeviceContext context)
        {
            double aspect = _sourceWidth * _displayPixelAspect / Math.Max(1, _sourceHeight);
            double target = (double)_surfaceWidth / Math.Max(1, _surfaceHeight);
            if (aspect >= target)
            {
                _presentationWidth = _surfaceWidth;
                _presentationHeight = (float)Math.Max(1, Math.Min(_surfaceHeight, _surfaceWidth / aspect));
            }
            else
            {
                _presentationWidth = (float)Math.Max(1, Math.Min(_surfaceWidth, _surfaceHeight * aspect));
                _presentationHeight = _surfaceHeight;
            }
            _presentationX = (_surfaceWidth - _presentationWidth) * 0.5f;
            _presentationY = (_surfaceHeight - _presentationHeight) * 0.5f;
            if (_presentationX > 0.5f || _presentationY > 0.5f)
                context.ClearRenderTargetView(_rtv, new SharpDX.Mathematics.Interop.RawColor4(0, 0, 0, 1));
            context.Rasterizer.SetViewport(_presentationX, _presentationY,
                _presentationWidth, _presentationHeight);
        }

        private void CreateGraphics()
        {
            var description = new SwapChainDescription
            {
                BufferCount = 2,
                ModeDescription = new ModeDescription(Math.Max(1, _windowWidth), Math.Max(1, _windowHeight),
                    new Rational(0, 1), DxgiFormat.B8G8R8A8_UNorm), // refresh from display, not HDMI FPS
                Usage = Usage.RenderTargetOutput,
                OutputHandle = _hwnd,
                SampleDescription = new SampleDescription(1, 0),
                IsWindowed = true,
                SwapEffect = SwapEffect.FlipDiscard,
                Flags = SwapChainFlags.None
            };
            // DXGI flip model is the modern Windows 10/11 windowed presentation
            // path. Keep the legacy blt-model as a driver/OS compatibility fallback.
            try
            {
                D3DDevice.CreateWithSwapChain(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                    description, out _device, out _swapChain);
            }
            catch (SharpDXException)
            {
                _swapChain?.Dispose(); _swapChain = null;
                _device?.Dispose(); _device = null;
                description.SwapEffect = SwapEffect.Discard;
                D3DDevice.CreateWithSwapChain(DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                    description, out _device, out _swapChain);
            }
            RefreshMonitorRate(force: true);
            _surfaceWidth = Math.Max(1, _windowWidth);
            _surfaceHeight = Math.Max(1, _windowHeight);
            CreateRenderTarget();

            var format = _inputMode == 0 ? DxgiFormat.R8_UNorm :
                _inputMode == 4 ? DxgiFormat.R16_UNorm :
                (_inputMode == 1 || _inputMode == 3) ? DxgiFormat.R8G8B8A8_UNorm : DxgiFormat.B8G8R8A8_UNorm;
            for (int i = 0; i < _uploadTextures.Length; i++)
            {
                _uploadTextures[i] = new Texture2D(_device, new Texture2DDescription
                {
                    Width = (_inputMode == 1 || _inputMode == 3) ? _sourceWidth / 2 : _sourceWidth,
                    Height = (_inputMode == 0 || _inputMode == 4) ? _sourceHeight + _sourceHeight / 2 : _sourceHeight,
                    ArraySize = 1, MipLevels = 1, Format = format,
                    BindFlags = BindFlags.ShaderResource, CpuAccessFlags = CpuAccessFlags.None,
                    Usage = D3DResourceUsage.Default, SampleDescription = new SampleDescription(1, 0)
                });
                _uploadViews[i] = new ShaderResourceView(_device, _uploadTextures[i]);
            }

            _convertedTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _sourceWidth, Height = _sourceHeight,
                ArraySize = 1, MipLevels = 1, Format = DxgiFormat.B8G8R8A8_UNorm,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None, Usage = D3DResourceUsage.Default,
                SampleDescription = new SampleDescription(1, 0)
            });
            _convertedRtv = new RenderTargetView(_device, _convertedTexture);
            _convertedSrv = new ShaderResourceView(_device, _convertedTexture);
            if (_useAdaptiveSharp) CreateAdaptiveSharpTarget();
            if (_interpolateFrames) CreateInterpolationTargets();

            // Textures supplémentaires créées UNIQUEMENT si un filtre est sélectionné.
            // En Off, aucun coût GPU/mémoire supplémentaire par rapport au moteur YUY2 stable.
            if (_antiAliasingMode != "Off")
            {
                CreateFilterTarget(out _aaTexture, out _aaRtv, out _aaSrv);
                if (_antiAliasingMode == "SMAA")
                {
                    CreateFilterTarget(out _edgeTexture, out _edgeRtv, out _edgeSrv);
                    CreateFilterTarget(out _weightTexture, out _weightRtv, out _weightSrv);
                }
            }

            using (var vertexCode = ShaderBytecode.Compile(Hlsl, "VS", "vs_4_0").Bytecode)
                _vertexShader = new VertexShader(_device, vertexCode);
            using (var conversionCode = ShaderBytecode.Compile(Hlsl, "ConvertPS", "ps_4_0").Bytecode)
                _convertShader = new PixelShader(_device, conversionCode);
            using (var pixelCode = ShaderBytecode.Compile(Hlsl, "PS", "ps_4_0").Bytecode)
                _pixelShader = new PixelShader(_device, pixelCode);
            if (_useAdaptiveSharp)
            {
                using (var code = ShaderBytecode.Compile(Hlsl, "AdaptiveSharpenPS", "ps_4_0").Bytecode)
                    _adaptiveSharpShader = new PixelShader(_device, code);
            }
            if (_interpolateFrames)
            {
                _interpParamsBuffer = new D3DBuffer(_device, new BufferDescription
                {
                    SizeInBytes = 16, BindFlags = BindFlags.ConstantBuffer,
                    Usage = D3DResourceUsage.Default, CpuAccessFlags = CpuAccessFlags.None
                });
                using (var code = ShaderBytecode.Compile(Hlsl + "\n" + InterpolationHlsl,
                    "IntermediatePS", "ps_4_0").Bytecode)
                    _interpShader = new PixelShader(_device, code);
                using (var code = ShaderBytecode.Compile(Hlsl + "\n" + InterpolationHlsl,
                    "CopyCurrentPS", "ps_4_0").Bytecode)
                    _interpCopyShader = new PixelShader(_device, code);
            }
            if (_antiAliasingMode != "Off")
            {
                string aaSource = Hlsl + "\n" + AntiAliasingHlsl;
                if (_antiAliasingMode == "FXAA")
                {
                    using (var code = ShaderBytecode.Compile(aaSource, "FxaaPS", "ps_4_0").Bytecode)
                        _fxaaShader = new PixelShader(_device, code);
                }
                else
                {
                    using (var code = ShaderBytecode.Compile(aaSource, "SmaaEdgePS", "ps_4_0").Bytecode)
                        _smaaEdgeShader = new PixelShader(_device, code);
                    using (var code = ShaderBytecode.Compile(aaSource, "SmaaWeightPS", "ps_4_0").Bytecode)
                        _smaaWeightShader = new PixelShader(_device, code);
                    using (var code = ShaderBytecode.Compile(aaSource, "SmaaBlendPS", "ps_4_0").Bytecode)
                        _smaaBlendShader = new PixelShader(_device, code);
                }
            }
            _paramsBuffer = new D3DBuffer(_device, new BufferDescription
            {
                SizeInBytes = 64, BindFlags = BindFlags.ConstantBuffer,
                Usage = D3DResourceUsage.Default, CpuAccessFlags = CpuAccessFlags.None
            });
            _sampler = new SamplerState(_device, new SamplerStateDescription
            {
                Filter = Filter.MinMagMipLinear,
                AddressU = TextureAddressMode.Clamp,
                AddressV = TextureAddressMode.Clamp,
                AddressW = TextureAddressMode.Clamp,
                ComparisonFunction = Comparison.Never,
                MinimumLod = 0,
                MaximumLod = float.MaxValue
            });
        }

        private void CreateAdaptiveSharpTarget()
        {
            _adaptiveTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _surfaceWidth, Height = _surfaceHeight,
                ArraySize = 1, MipLevels = 1, Format = DxgiFormat.B8G8R8A8_UNorm,
                Usage = D3DResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None,
                SampleDescription = new SampleDescription(1, 0)
            });
            _adaptiveRtv = new RenderTargetView(_device, _adaptiveTexture);
            _adaptiveSrv = new ShaderResourceView(_device, _adaptiveTexture);
        }

        private void ReleaseAdaptiveSharpTarget()
        {
            _adaptiveSrv?.Dispose(); _adaptiveSrv = null;
            _adaptiveRtv?.Dispose(); _adaptiveRtv = null;
            _adaptiveTexture?.Dispose(); _adaptiveTexture = null;
        }

        private void CreateInterpolationTargets()
        {
            _interpPrevious = CreateInterpolationTexture();
            _interpCurrent = CreateInterpolationTexture();
            _interpPreviousSrv = new ShaderResourceView(_device, _interpPrevious);
            _interpCurrentSrv = new ShaderResourceView(_device, _interpCurrent);
            _hasPreviousFrame = false;
            _interpolationRemainder = 0;
        }

        private Texture2D CreateInterpolationTexture()
        {
            return new Texture2D(_device, new Texture2DDescription
            {
                Width = _surfaceWidth, Height = _surfaceHeight,
                ArraySize = 1, MipLevels = 1, Format = DxgiFormat.B8G8R8A8_UNorm,
                Usage = D3DResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None,
                SampleDescription = new SampleDescription(1, 0)
            });
        }

        private void ReleaseInterpolationTargets()
        {
            _interpPreviousSrv?.Dispose(); _interpPreviousSrv = null;
            _interpCurrentSrv?.Dispose(); _interpCurrentSrv = null;
            _interpPrevious?.Dispose(); _interpPrevious = null;
            _interpCurrent?.Dispose(); _interpCurrent = null;
            _hasPreviousFrame = false;
        }

        private void CreateFilterTarget(out Texture2D texture, out RenderTargetView target, out ShaderResourceView view)
        {
            texture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _sourceWidth, Height = _sourceHeight,
                ArraySize = 1, MipLevels = 1, Format = DxgiFormat.B8G8R8A8_UNorm,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None, Usage = D3DResourceUsage.Default,
                SampleDescription = new SampleDescription(1, 0)
            });
            target = new RenderTargetView(_device, texture);
            view = new ShaderResourceView(_device, texture);
        }

        private void CreateRenderTarget()
        {
            using (var backBuffer = _swapChain.GetBackBuffer<Texture2D>(0))
                _rtv = new RenderTargetView(_device, backBuffer);
        }

        private void ResizeSwapChainIfNecessary()
        {
            int w = _windowWidth, h = _windowHeight;
            if (w < 1 || h < 1 || w == _surfaceWidth && h == _surfaceHeight) return;
            _device.ImmediateContext.OutputMerger.SetTargets((RenderTargetView)null);
            _rtv.Dispose();
            _rtv = null;
            ReleaseInterpolationTargets();
            ReleaseAdaptiveSharpTarget();
            _device.ImmediateContext.ClearState();
            _swapChain.ResizeBuffers(2, w, h, DxgiFormat.B8G8R8A8_UNorm, SwapChainFlags.None);
            _surfaceWidth = w; _surfaceHeight = h;
            CreateRenderTarget();
            if (_useAdaptiveSharp) CreateAdaptiveSharpTarget();
            if (_interpolateFrames) CreateInterpolationTargets();
        }

        private void UploadSample(Sample sample)
        {
            _uploadIndex = (_uploadIndex + 1) % _uploadTextures.Length;
            var uploadTexture = _uploadTextures[_uploadIndex];
            using (var buffer = sample.ConvertToContiguousBuffer())
            {
                var lockable = (IMFLockedMediaBuffer)Marshal.GetTypedObjectForIUnknown(
                    buffer.NativePointer, typeof(IMFLockedMediaBuffer));
                IntPtr data = IntPtr.Zero;
                bool locked = false;
                try
                {
                    int rows = (_inputMode == 0 || _inputMode == 4) ? _sourceHeight + _sourceHeight / 2 : _sourceHeight;
                    int rowBytes = _inputMode == 0 ? _sourceWidth :
                                   _inputMode == 4 ? _sourceWidth * 2 :
                                   (_inputMode == 1 || _inputMode == 3) ? _sourceWidth * 2 : _sourceWidth * 4;
                    int required = checked(rows * rowBytes);
                    // IMF2DBuffer provides an authoritative tightly packed copy.
                    // Query and copy BEFORE IMFMediaBuffer::Lock: some drivers forbid
                    // calling both buffer access methods concurrently.
                    if (!_flipRgbRows && lockable.GetCurrentLength(out int reportedLength) >= 0 &&
                        reportedLength != required)
                    {
                        if (_frameBuffer == null || _frameBuffer.Length != required)
                            _frameBuffer = new byte[required];
                        if (NativeVideoMetadata.TryCopyContiguous(buffer, _frameBuffer))
                        {
                            var linearPin = GCHandle.Alloc(_frameBuffer, GCHandleType.Pinned);
                            try
                            {
                                _device.ImmediateContext.UpdateSubresource(
                                    new DataBox(linearPin.AddrOfPinnedObject(), rowBytes, 0), uploadTexture, 0);
                            }
                            finally { linearPin.Free(); }
                            if (!_lastUploadWasRepacked)
                                FrameGenerationDebugLog.Log(DebugLogFlags.CaptureSession,
                                    "Video sample: padded IMF2DBuffer copied using ContiguousCopyTo (true row layout).");
                            _lastUploadWasRepacked = true;
                            return;
                        }
                    }
                    Marshal.ThrowExceptionForHR(lockable.Lock(out data, out int maxLength, out int length));
                    locked = true;
                    if (length < required)
                        throw new InvalidOperationException(Localization.T("Sample HDMI trop court."));

                    // Dans le cas habituel (YUY2 compact 1080p60), UploadSubresource
                    // transfère directement depuis le pointeur MF vers D3D11.
                    // Plus de Marshal.Copy vers 4 Mo de mémoire managée, ni GCHandle.
                    if (length == required)
                    {
                        if (!_flipRgbRows)
                        {
                            _device.ImmediateContext.UpdateSubresource(
                                new DataBox(data, rowBytes, 0), uploadTexture, 0);
                            _lastUploadWasRepacked = false;
                            return;
                        }
                    }

                    // On padded UVC frames, prefer the driver's stride to any
                    // heuristic based on allocation size. IMF2DBuffer was tried
                    // before Lock() above.
                    int pitch = _advertisedSourceStride > 0 && _advertisedSourceStride >= rowBytes &&
                        (long)_advertisedSourceStride * rows <= length
                        ? _advertisedSourceStride : length / rows;
                    if (pitch < rowBytes || (long)pitch * rows > length) pitch = rowBytes;
                    int paddedYRows = _sourceHeight;
                    if ((_inputMode == 0 || _inputMode == 4) && length != required)
                    {
                        int[] candidates = { rowBytes, ((rowBytes + 63) / 64) * 64,
                            ((rowBytes + 127) / 128) * 128, ((rowBytes + 255) / 256) * 256 };
                        foreach (int candidate in candidates)
                        {
                            if (candidate <= 0 || length % candidate != 0) continue;
                            int possibleHeight = length / candidate * 2 / 3;
                            if (possibleHeight >= _sourceHeight && possibleHeight <= _sourceHeight + 64 &&
                                (long)possibleHeight * 3 / 2 * candidate == length)
                            {
                                pitch = candidate;
                                paddedYRows = possibleHeight;
                                break;
                            }
                        }
                    }

                    // Le rowPitch de D3D11 gère directement les lignes alignées
                    // YUY2/RGB sans recopie ; NV12 avec plans Y décalés ou RGB
                    // bottom-up gardent un repli sûr.
                    if (paddedYRows == _sourceHeight && !_flipRgbRows &&
                        (long)pitch * rows <= length)
                    {
                        _device.ImmediateContext.UpdateSubresource(
                            new DataBox(data, pitch, 0), uploadTexture, 0);
                        _lastUploadWasRepacked = false;
                        return;
                    }

                    if (_frameBuffer == null || _frameBuffer.Length != required)
                        _frameBuffer = new byte[required];
                    for (int y = 0; y < rows; y++)
                    {
                        int sourceRow = (_inputMode == 0 || _inputMode == 4) && y >= _sourceHeight
                            ? paddedYRows + y - _sourceHeight :
                            (_flipRgbRows ? rows - 1 - y : y);
                        if ((long)(sourceRow + 1) * pitch > length)
                            throw new InvalidOperationException(Localization.T("Stride du sample HDMI invalide."));
                        Marshal.Copy(IntPtr.Add(data, sourceRow * pitch),
                            _frameBuffer, y * rowBytes, rowBytes);
                    }
                    var pinned = GCHandle.Alloc(_frameBuffer, GCHandleType.Pinned);
                    try
                    {
                        _device.ImmediateContext.UpdateSubresource(
                            new DataBox(pinned.AddrOfPinnedObject(), rowBytes, 0), uploadTexture, 0);
                    }
                    finally { pinned.Free(); }
                    if (!_lastUploadWasRepacked)
                        FrameGenerationDebugLog.Log(DebugLogFlags.CaptureSession,
                            "Video sample: row repack path length=" + length + ", rowBytes=" + rowBytes +
                            ", pitch=" + pitch + ", paddedYRows=" + paddedYRows);
                    _lastUploadWasRepacked = true;
                }
                finally
                {
                    if (locked) lockable.Unlock();
                    Marshal.ReleaseComObject(lockable);
                }
            }
        }

        private struct ShaderConstants
        {
            public Vector4 Dimensions;
            public Vector4 Settings;
            public Vector4 PostOptions;
            public Vector4 ChromaCoordinates;
        }

        private int Draw()
        {
            if (_interpolateFrames && !_canGenerateFrames)
                InvalidateInterpolationHistory();
            var context = _device.ImmediateContext;
            // Negative or zero enabled sharpening means softness/neutrality;
            // never override that explicit user choice with adaptive sharpening.
            bool adaptiveSharp = _useAdaptiveSharp &&
                (!_profile.SharpenEnabled || _profile.SharpenAmount > 0) &&
                (_surfaceWidth > _sourceWidth * 1.01 || _surfaceHeight > _sourceHeight * 1.01);
            _lastAdaptiveSharpenActive = adaptiveSharp;
            var options = new ShaderConstants
            {
                Dimensions = new Vector4(_sourceWidth, _sourceHeight, _surfaceWidth, _surfaceHeight),
                // Only one sharpening stage: adaptive at display resolution OR
                // legacy unsharp at source resolution. No accidental double sharpen.
                Settings = new Vector4(!adaptiveSharp && _gpuEnhancementsEnabled && _profile.SharpenEnabled ?
                    (_profile.SharpenAmount >= 0
                        ? Math.Min(100, _profile.SharpenAmount) / 65f
                        : Math.Max(-100, _profile.SharpenAmount) / 100f) : 0f,
                    _inputMode, _matrix, _range),
                PostOptions = new Vector4(_chromaMode, _debandAmount,
                    _highQualityUpscale &&
                    (_surfaceWidth > _sourceWidth * 1.01 || _surfaceHeight > _sourceHeight * 1.01)
                        ? 1f : 0f,
                    adaptiveSharp ? (_profile.SharpenEnabled && _profile.SharpenAmount > 0
                        ? Math.Min(0.25f, _profile.SharpenAmount / 500f) : 0.12f) : 0f),
                ChromaCoordinates = new Vector4(_chromaOffsetX, _chromaOffsetY,
                    (_inputMode == 0 || _inputMode == 4) ? _chromaDebugView : 0, 0)
            };
            context.UpdateSubresource(ref options, _paramsBuffer);
            context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            context.VertexShader.Set(_vertexShader);
            context.PixelShader.SetSampler(0, _sampler);
            context.PixelShader.SetConstantBuffer(0, _paramsBuffer);

            // Unscaled, zero-sharpen frames can be decoded directly into the
            // backbuffer: one GPU render pass instead of two (especially 4K).
            bool noSharpen = !_gpuEnhancementsEnabled || !_profile.SharpenEnabled || _profile.SharpenAmount == 0;
            bool directConversion = !_canGenerateFrames && _chromaDebugView == 0 && _antiAliasingMode == "Off" && noSharpen && _debandAmount == 0f &&
                                    _sourceWidth == _surfaceWidth && _sourceHeight == _surfaceHeight &&
                                    Math.Abs(_displayPixelAspect - 1.0) < 0.0001;
            if (directConversion)
            {
                context.OutputMerger.SetTargets(_rtv);
                context.Rasterizer.SetViewport(0, 0, _surfaceWidth, _surfaceHeight);
                context.PixelShader.Set(_convertShader);
                context.PixelShader.SetShaderResource(0, _uploadViews[_uploadIndex]);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(0, null);
                _swapChain.Present(_previewVsync ? 1 : 0, PresentFlags.None);
                return 1;
            }

            // Étape 1 : décodage YUY2/NV12/UYVY en RGB, une fois par pixel.
            context.OutputMerger.SetTargets(_convertedRtv);
            context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
            context.PixelShader.Set(_convertShader);
            context.PixelShader.SetShaderResource(0, _uploadViews[_uploadIndex]);
            context.Draw(3, 0);
            context.PixelShader.SetShaderResource(0, null);

            // Passe AA facultative, avant le sharpen. Lorsque la netteté est
            // coupée et qu'il n'y a pas de redimensionnement, AA -> backbuffer.
            bool aaDirect = !_canGenerateFrames && _antiAliasingMode != "Off" && noSharpen && _debandAmount == 0f &&
                            _sourceWidth == _surfaceWidth && _sourceHeight == _surfaceHeight &&
                            Math.Abs(_displayPixelAspect - 1.0) < 0.0001;
            if (_antiAliasingMode == "FXAA")
            {
                context.OutputMerger.SetTargets(aaDirect ? _rtv : _aaRtv);
                context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
                context.PixelShader.Set(_fxaaShader);
                context.PixelShader.SetShaderResource(1, _convertedSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(1, null);
            }
            else if (_antiAliasingMode == "SMAA")
            {
                // Détection des bords à partir de la même image RGB que FXAA.
                context.OutputMerger.SetTargets(_edgeRtv);
                context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
                context.PixelShader.Set(_smaaEdgeShader);
                context.PixelShader.SetShaderResource(1, _convertedSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(1, null);

                // Poids spatiaux ; aucune lecture en conflit avec le RTV actif.
                context.OutputMerger.SetTargets(_weightRtv);
                context.PixelShader.Set(_smaaWeightShader);
                context.PixelShader.SetShaderResource(2, _edgeSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(2, null);

                context.OutputMerger.SetTargets(aaDirect ? _rtv : _aaRtv);
                context.PixelShader.Set(_smaaBlendShader);
                context.PixelShader.SetShaderResource(1, _convertedSrv);
                context.PixelShader.SetShaderResource(3, _weightSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(1, null);
                context.PixelShader.SetShaderResource(3, null);
            }
            if (aaDirect)
            {
                _swapChain.Present(_previewVsync ? 1 : 0, PresentFlags.None);
                return 1;
            }

            // Dernière passe : échantillonnage/affichage, sharpen facultatif.
            // Si AA est activé, on traite la texture AA et non l'entrée brute.
            context.OutputMerger.SetTargets(adaptiveSharp ? _adaptiveRtv : _rtv);
            if (adaptiveSharp)
                context.ClearRenderTargetView(_adaptiveRtv,
                    new SharpDX.Mathematics.Interop.RawColor4(0, 0, 0, 1));
            SetPresentationViewport(context);
            context.PixelShader.Set(_pixelShader);
            context.PixelShader.SetShaderResource(1, _antiAliasingMode == "Off" ? _convertedSrv : _aaSrv);
            context.Draw(3, 0);
            context.PixelShader.SetShaderResource(1, null);
            if (adaptiveSharp)
            {
                // Upscale is complete; now sample at final display resolution.
                // Unbind the intermediate RTV before using it as a texture.
                context.OutputMerger.SetTargets(_rtv);
                context.Rasterizer.SetViewport(0, 0, _surfaceWidth, _surfaceHeight);
                context.PixelShader.Set(_adaptiveSharpShader);
                context.PixelShader.SetShaderResource(6, _adaptiveSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(6, null);
            }
            return PresentWithOptionalInterpolation();
        }

        // Refresh rate is read from the MONITOR CONTAINING THE WINDOW, not from
        // the HDMI capture FPS or the primary monitor. Re-query after window moves.
        private void RefreshMonitorRate(bool force = false)
        {
            long now = Stopwatch.GetTimestamp();
            if (!force && (now - _lastMonitorRefreshQueryTick) < Stopwatch.Frequency * 2) return;
            _lastMonitorRefreshQueryTick = now;
            try
            {
                string deviceName = Screen.FromHandle(_hwnd).DeviceName;
                NativeDisplayMode mode = new NativeDisplayMode();
                mode.Size = (short)Marshal.SizeOf(typeof(NativeDisplayMode));
                if (EnumDisplaySettings(deviceName, -1, ref mode) && mode.DisplayFrequency >= 24 && mode.DisplayFrequency <= 1000)
                {
                    if (Math.Abs(_monitorRefreshHz - mode.DisplayFrequency) > 0.5)
                    {
                        InvalidateInterpolationHistory();
                        FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration,
                            "Monitor refresh changed: " + _monitorRefreshHz.ToString("0.##") +
                            " -> " + mode.DisplayFrequency + " Hz (reset frame history)");
                    }
                    _monitorRefreshHz = mode.DisplayFrequency;
                }
            }
            catch { /* Keep last known display refresh; never stop HDMI capture. */ }
        }

        private void UpdateObservedCadence(long timestamp)
        {
            long arrival = Stopwatch.GetTimestamp();
            double seconds = 0;
            if (_lastSourceTimestamp != long.MinValue && timestamp > _lastSourceTimestamp)
            {
                seconds = (timestamp - _lastSourceTimestamp) / 10000000.0; // MF timestamp = 100 ns units
            }
            else if (_lastSourceArrivalTick != 0 && arrival > _lastSourceArrivalTick)
            {
                seconds = (arrival - _lastSourceArrivalTick) / (double)Stopwatch.Frequency;
            }

            _lastSourceTimestamp = timestamp;
            _lastSourceArrivalTick = arrival;

            if (seconds > 0.20)
            {
                InvalidateInterpolationHistory();
                FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration,
                    "Capture frame gap " + (seconds * 1000.0).ToString("0.0") + " ms: interpolation history cleared");
            }
            if (seconds <= 0.001 || seconds > 1.0) return;
            double fps = 1.0 / seconds;
            fps = Math.Max(1.0, Math.Min(240.0, fps));
            if (_observedSourceFps <= 1.0)
                _observedSourceFps = fps;
            else
                _observedSourceFps = _observedSourceFps * 0.85 + fps * 0.15;
        }

        private void SuspendInterpolation(string reason)
        {
            if (_interpolationSuspended) return;
            _interpolationSuspended = true;
            InvalidateInterpolationHistory();
            _slowInterpolationFrames = 0;
            _interpolationRetryAfterTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
            FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration, reason);
        }

        private void RetryInterpolationIfReady()
        {
            if (!_interpolationSuspended) return;
            long now = Stopwatch.GetTimestamp();
            if (now < _interpolationRetryAfterTick) return;
            _interpolationSuspended = false;
            InvalidateInterpolationHistory();
            _slowInterpolationFrames = 0;
            FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration, Localization.F("Interpolation resumed: observedSourceFps={0:0.00} monitorHz={1:0.00}", EffectiveSourceFps, _monitorRefreshHz));
        }

        private void LogDebugSnapshot()
        {
            if (!FrameGenerationDebugLog.IsEnabled(DebugLogFlags.FrameGeneration)) return;
            long now = Stopwatch.GetTimestamp();
            if (_lastDebugLogTick != 0 && now - _lastDebugLogTick < Stopwatch.Frequency * 2)
                return;
            long received = Interlocked.Read(ref _receivedSamples);
            long presented = Interlocked.Read(ref _presentedSamples);
            long generated = Interlocked.Read(ref _generatedSamples);
            double elapsed = _lastDebugLogTick == 0 ? 0 : (now - _lastDebugLogTick) / (double)Stopwatch.Frequency;
            double recvRate = elapsed > 0 ? (received - _lastDebugReceivedSamples) / elapsed : 0;
            double presentRate = elapsed > 0 ? (presented - _lastDebugPresentedSamples) / elapsed : 0;
            double genRate = elapsed > 0 ? (generated - _lastDebugGeneratedSamples) / elapsed : 0;
            FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration, Localization.F(
                "FrameGen snapshot: observed={0:0.00} selected={1:0.00} monitor={2:0.00} receivedRate={3:0.00} presentCallsRate={4:0.00} generatedDrawCallsRate={5:0.00} extraFramesLast={6} canGenerate={7} suspended={8} cpuRenderAndPresentMs={9:0.00} resetHistory={10} pacingWaits={11}",
                EffectiveSourceFps, _requestedSourceFps, _monitorRefreshHz,
                recvRate, presentRate, genRate, _lastExtraFramesPresented,
                _canGenerateFrames ? 1 : 0, _interpolationSuspended ? 1 : 0, _lastDrawMs,
                _historyResets, _pacedFrameWaits));
            FrameGenerationDebugLog.Log(DebugLogFlags.FrameGeneration,
                "Pipeline sample: CPU upload submission=" + _lastUploadMs.ToString("0.00") +
                " ms, CPU draw+Present=" + _lastDrawMs.ToString("0.00") +
                " ms, total=" + _lastPipelineMs.ToString("0.00") + " ms");
            _lastDebugLogTick = now;
            _lastDebugReceivedSamples = received;
            _lastDebugPresentedSamples = presented;
            _lastDebugGeneratedSamples = generated;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NativeDisplayMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public short SpecVersion, DriverVersion, Size, DriverExtra;
            public int Fields;
            public int PositionX, PositionY, DisplayOrientation, DisplayFixedOutput;
            public short Color, Duplex, YResolution, TTOption, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
            public short LogPixels;
            public int BitsPerPixel, PixelsWidth, PixelsHeight, DisplayFlags, DisplayFrequency;
            public int IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref NativeDisplayMode mode);

        private void InvalidateInterpolationHistory()
        {
            if (!_interpolateFrames) return;
            if (_hasPreviousFrame) _historyResets++;
            _hasPreviousFrame = false;
            _interpolationRemainder = 0;
        }

        // The current design decodes and presents on the SAME worker. We can
        // pace small intervals, but a separate renderer/reader is a larger
        // architectural change and cannot be safely simulated here.
        private void WaitUntilInterpolationSlot(long cycleStart, double delayMs)
        {
            if (!_running || delayMs <= 0.0) return;
            long deadline = cycleStart + (long)(delayMs * Stopwatch.Frequency / 1000.0);
            while (_running)
            {
                long remaining = deadline - Stopwatch.GetTimestamp();
                if (remaining <= 0) break;
                double leftMs = remaining * 1000.0 / Stopwatch.Frequency;
                if (leftMs > 2.0) Thread.Sleep(1);
                else if (leftMs > 0.35) Thread.Sleep(0);
                else Thread.SpinWait(36);
            }
            _pacedFrameWaits++;
        }

        // If ×5 is chosen on an 80 Hz screen with 60 Hz HDMI, we MUST NOT
        // block the capture worker for five V-Sync presents per HDMI sample.
        // This fractional budget produces at most the display refresh rate.
        private int CountIntermediateFrames()
        {
            RefreshMonitorRate();
            double desired = Math.Min(_interpolationFactor, _monitorRefreshHz / EffectiveSourceFps);
            if (desired <= 1.001) { _interpolationRemainder = 0; return 0; }
            _interpolationRemainder += desired - 1.0;
            int count = Math.Min(_interpolationFactor - 1, (int)_interpolationRemainder);
            _interpolationRemainder -= count;
            return Math.Max(0, count);
        }

        private void PresentNative(bool respectVsync = true)
        {
            _swapChain.Present(_previewVsync && respectVsync ? 1 : 0, PresentFlags.None);
        }

        private int PresentWithOptionalInterpolation()
        {
            if (!_canGenerateFrames)
            {
                InvalidateInterpolationHistory();
                _lastExtraFramesPresented = 0;
                PresentNative();
                return 1;
            }

            int extraFrames = _hasPreviousFrame ? CountIntermediateFrames() : 0;
            _lastExtraFramesPresented = extraFrames;
            var context = _device.ImmediateContext;
            // Capture the final RGB output on the GPU, without CPU readback.
            // Release our temporary backbuffer reference before any flip Present.
            context.OutputMerger.SetTargets((RenderTargetView)null);
            using (var backBuffer = _swapChain.GetBackBuffer<Texture2D>(0))
                context.CopyResource(backBuffer, _interpCurrent);

            if (extraFrames > 0 && _running)
            {
                context.PixelShader.Set(_interpShader);
                context.PixelShader.SetShaderResource(4, _interpPreviousSrv);
                context.PixelShader.SetShaderResource(5, _interpCurrentSrv);
                context.PixelShader.SetConstantBuffer(1, _interpParamsBuffer);
                long cycleStart = Stopwatch.GetTimestamp();
                double stepMs = 1000.0 / Math.Max(EffectiveSourceFps, 1.0) / (extraFrames + 1);
                for (int i = 1; i <= extraFrames && _running; i++)
                {
                    // One constant per fractional time step, not repeated ×2 frames.
                    var fraction = new Vector4((float)i / (extraFrames + 1), 0, 0, 0);
                    context.UpdateSubresource(ref fraction, _interpParamsBuffer);
                    context.OutputMerger.SetTargets(_rtv);
                    context.Rasterizer.SetViewport(0, 0, _surfaceWidth, _surfaceHeight);
                    context.Draw(3, 0);
                    // If the monitor cannot hold all requested V-Sync intervals,
                    // avoid turning the HDMI reader into a slow presentation loop.
                    bool syncSlot = _monitorRefreshHz >= EffectiveSourceFps * (extraFrames + 1) - 0.5;
                    PresentNative(syncSlot);
                    Interlocked.Increment(ref _generatedSamples);
                    // DXGI V-Sync cannot guarantee evenly spaced 60 -> 120
                    // presents on e.g. a 180 Hz monitor (1.5 refreshes/frame).
                    // Time each interpolation slot even WITH V-Sync enabled.
                    // Still bounded by a single source-frame interval.
                    double refreshPeriodMs = 1000.0 / Math.Max(1.0, _monitorRefreshHz);
                    // When VSync exactly matches the slot duration, the Present
                    // sequence itself supplies pacing; avoid a second CPU wait.
                    if (!_previewVsync || !syncSlot || Math.Abs(refreshPeriodMs - stepMs) > 0.25)
                        WaitUntilInterpolationSlot(cycleStart, stepMs * i);
                }
                context.PixelShader.SetShaderResource(4, null);
                context.PixelShader.SetShaderResource(5, null);
                context.PixelShader.SetConstantBuffer(1, null);
                // Backbuffer 0 rotates with flip presentation. Rebind before draw.
                context.OutputMerger.SetTargets(_rtv);
                context.PixelShader.Set(_interpCopyShader);
                context.PixelShader.SetShaderResource(5, _interpCurrentSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(5, null);
            }
            // No synthetic frame was needed: original GPU output remains valid.
            // The last image of each sequence is always the real capture frame.
            PresentNative();
            var tmpTex = _interpPrevious;
            _interpPrevious = _interpCurrent;
            _interpCurrent = tmpTex;
            var tmpSrv = _interpPreviousSrv;
            _interpPreviousSrv = _interpCurrentSrv;
            _interpCurrentSrv = tmpSrv;
            _hasPreviousFrame = true;
            return extraFrames + 1;
        }

        private void DisposeGraphics()
        {
            if (_device != null)
                _device.ImmediateContext.ClearState();
            _rtv?.Dispose(); _rtv = null;
            ReleaseInterpolationTargets();
            ReleaseAdaptiveSharpTarget();
            _adaptiveSharpShader?.Dispose(); _adaptiveSharpShader = null;
            _interpShader?.Dispose(); _interpShader = null;
            _interpCopyShader?.Dispose(); _interpCopyShader = null;
            _interpParamsBuffer?.Dispose(); _interpParamsBuffer = null;
            _convertedRtv?.Dispose(); _convertedRtv = null;
            _convertedSrv?.Dispose(); _convertedSrv = null;
            _convertedTexture?.Dispose(); _convertedTexture = null;
            _convertShader?.Dispose(); _convertShader = null;
            _fxaaShader?.Dispose(); _fxaaShader = null;
            _smaaEdgeShader?.Dispose(); _smaaEdgeShader = null;
            _smaaWeightShader?.Dispose(); _smaaWeightShader = null;
            _smaaBlendShader?.Dispose(); _smaaBlendShader = null;
            _aaRtv?.Dispose(); _aaRtv = null;
            _aaSrv?.Dispose(); _aaSrv = null;
            _aaTexture?.Dispose(); _aaTexture = null;
            _edgeRtv?.Dispose(); _edgeRtv = null;
            _edgeSrv?.Dispose(); _edgeSrv = null;
            _edgeTexture?.Dispose(); _edgeTexture = null;
            _weightRtv?.Dispose(); _weightRtv = null;
            _weightSrv?.Dispose(); _weightSrv = null;
            _weightTexture?.Dispose(); _weightTexture = null;
            for (int i = 0; i < _uploadTextures.Length; i++)
            {
                _uploadViews[i]?.Dispose(); _uploadViews[i] = null;
                _uploadTextures[i]?.Dispose(); _uploadTextures[i] = null;
            }
            _sampler?.Dispose(); _sampler = null;
            _paramsBuffer?.Dispose(); _paramsBuffer = null;
            _pixelShader?.Dispose(); _pixelShader = null;
            _vertexShader?.Dispose(); _vertexShader = null;
            _swapChain?.Dispose(); _swapChain = null;
            _device?.Dispose(); _device = null;
        }

        public void Dispose()
        {
            _running = false;
            // ReadSample est synchrone et peut bloquer si aucun HDMI n'arrive.
            // Stopper la boucle puis, si nécessaire, Shutdown() réveille le reader.
            // La source activée sera ensuite retirée du cache via ShutdownObject()
            // dans CaptureSession.Stop(), avant la capture suivante.
            if (_thread == null) return;
            if (!_thread.Join(350))
            {
                try { _source.Shutdown(); } catch { }
                if (!_thread.Join(3000))
                    throw new TimeoutException(Localization.T("Le thread de capture DirectX 11 n’a pas pu être arrêté. Redémarre Broadcaster avant une nouvelle capture."));
            }
            _thread = null;
        }
    }
}
