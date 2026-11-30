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
        private readonly int _chromaMode; // 0 standard, 1 bicubic, 2 adaptive, 3 luma-guided, 4 ultra, 5 repair
        private readonly int _chromaDebugView; // 0 normal, 1 split, 2 amplified difference
        private float _chromaOffsetX = 0.5f;
        private float _chromaOffsetY = 0.5f;
        private volatile bool _lastAdaptiveSharpenActive;
        private Texture2D _restoreTexture;
        private RenderTargetView _restoreRtv;
        private ShaderResourceView _restoreSrv;
        private PixelShader _restoreShader;
        private readonly float _restorationAmount;
        private readonly float _deblockAmount, _deringAmount;
        private bool FullPipelineDiagnostic => _chromaDebugView >= 3;
        private bool AmplifyPostProcess => _chromaDebugView >= AppConfig.PostGainMode;
        private bool NeedsDiagnosticReference => AmplifyPostProcess || _chromaDebugView == 3 || _chromaDebugView == 4 || _chromaDebugView == 5 || _chromaDebugView == 9;
        private int PostProcessGain => AmplifyPostProcess ? _chromaDebugView - AppConfig.PostGainMode + 1 : 1;
        private Texture2D _gainReferenceTexture;
        private RenderTargetView _gainReferenceRtv;
        private ShaderResourceView _gainReferenceSrv;
        private volatile string _lastRenderPath = "waiting for first frame";
        private int _lastRenderPathKind = -1;
        private Texture2D _comparisonTexture;
        private RenderTargetView _comparisonRtv;
        private ShaderResourceView _comparisonSrv;
        private PixelShader _comparisonShader;
        private bool UseRestoration => _restorationAmount > 0f || _debandAmount > 0f || _deblockAmount > 0f || _deringAmount > 0f;
        private readonly float _debandAmount; // 0..1, zéro = aucun traitement GPU supplémentaire
        // Trois surfaces d'upload évitent de réécrire une texture encore lue
        // par le GPU au moment d'une nouvelle image HDMI à 60 FPS.
        private readonly Texture2D[] _uploadTextures = new Texture2D[3];
        private readonly ShaderResourceView[] _uploadViews = new ShaderResourceView[3];
        private int _uploadIndex = -1;
        private VertexShader _vertexShader;
        private PixelShader _pixelShader;
        private SamplerState _sampler;
        private D3DBuffer _paramsBuffer, _superParamsBuffer, _referenceParamsBuffer;
        private ShaderConstants _cachedParams, _cachedSuperParams, _cachedReferenceParams;
        private bool _paramsValid, _superParamsValid, _referenceParamsValid;
        private byte[] _frameBuffer;
        private int _sourceWidth, _sourceHeight, _inputMode;
        private int _surfaceWidth, _surfaceHeight;
        private int _matrix, _range;
        private int _advertisedSourceStride;
        private double _displayPixelAspect = 1.0;
        private float _presentationX, _presentationY, _presentationWidth, _presentationHeight;
        private readonly bool _highQualityUpscale;
        private readonly int _superScaleMode; // 1 Catmull 2x, 2 edge 4/3x, 3 edge 2x, 4 Lanczos2 2x
        private int _superWidth, _superHeight;
        private Texture2D _superTexture;
        private RenderTargetView _superRtv;
        private ShaderResourceView _superSrv;
        private PixelShader _superReconstructShader, _superResolveShader;
        private readonly bool _edgeDirectedUpscale;
        private readonly int _reconstructionLevel; // 0=legacy, 1=Ultra, 2=Extreme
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
                string chroma = !nv12 ? (_inputMode == 1 || _inputMode == 3 ? (_chromaMode > 0 && _chromaMode < 5 ? "4:2:2 avancé" : "4:2:2 standard") : "non applicable") : _chromaDebugView == 1 ? "A/B Standard / Guidé" :
                    _chromaDebugView == 2 ? "différences amplifiées ×8" :
                    _chromaMode == 5 ? "Repair — chroma guidée sans extrapolation" : _chromaMode == 4 ? "Ultra 5x5 guidé" : _chromaMode == 3 ? "guidé par la luminance" : _chromaMode == 2 ? "adaptatif" :
                    _chromaMode == 1 ? "bicubique" : "standard";
                bool upscale = _presentationWidth > _sourceWidth * 1.01 || _presentationHeight > _sourceHeight * 1.01;
                return "DX11 " + format + " " + _sourceWidth + "×" + _sourceHeight +
                    " → " + _surfaceWidth + "×" + _surfaceHeight +
                    " | chroma: " + chroma +
                    " | " + (_matrix == 0 ? "BT.709" : "BT.601") + "/" + (_range == 1 ? "Full" : "Limited") +
                    " | site: " + _chromaOffsetX.ToString("0.0") + "/" + _chromaOffsetY.ToString("0.0") +
                    " | profil: " + _profile.Name + " | GPU: " + (_gpuEnhancementsEnabled ? "ON" : "OFF") +
                    " | chemin soumis: " + _lastRenderPath +
                    " | diagnostic: " + (FullPipelineDiagnostic ? (_chromaDebugView == 3 ? "A/B complet" : _chromaDebugView == 4 ? "différence complète x8" : _chromaDebugView == 5 ? "A/B zoom x2" : _chromaDebugView == 6 ? "ROUGE FORCÉ" : _chromaDebugView == 7 ? "NÉGATIF" : _chromaDebugView == 8 ? "FLOU FORT" : _chromaDebugView == 9 ? "différence x32" : AmplifyPostProcess ? "AMPLIFICATION x" + PostProcessGain : "NIVEAUX DE GRIS") : "normal/chroma") +
                    " | bruit: " + (_restorationAmount * 100).ToString("0") + "% | blocs: " + (_deblockAmount*100).ToString("0") + "% | halos: " + (_deringAmount*100).ToString("0") + "% | deband: " + (_debandAmount * 100).ToString("0") + "% | AA: " + _antiAliasingMode +
                    " | redim: " + (_superScaleMode > 0 ? "Super resolution " + _superWidth + "x" + _superHeight : _reconstructionLevel > 0 ? (_reconstructionLevel == 2 ? "Extreme (actif même en natif)" : "Ultra (actif même en natif)") : _presentationWidth < _sourceWidth*0.99 || _presentationHeight < _sourceHeight*0.99 ? (_highQualityUpscale ? "aire 4 taps" : "bilinéaire") : upscale ? (_highQualityUpscale ? (_edgeDirectedUpscale ? "contours adaptatifs" : "Catmull-Rom 9 taps") : "bilinéaire") : "inactif (taille native)") +
                    " | netteté adaptative: " + (_lastAdaptiveSharpenActive ? "active" : "inactive") +
                    " | sharpen: " + (_gpuEnhancementsEnabled && _profile.SharpenEnabled ? _profile.SharpenAmount : 0) +
                    " | interp: ×" + _interpolationFactor + " | traitement CPU/Present: " + _lastPipelineMs.ToString("0.0") + " ms";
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
                float4 ChromaCoordinates; // horizontal offset, vertical offset, chroma-only diagnostic, denoise strength
                float4 RestorationOptions; // deblock, dering, full pipeline diagnostic, reconstruction level
                float4 Presentation; // x, y, image viewport width, height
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
                if (tenBit) yuv *= 65535.0/65472.0;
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
                float4 distance = abs(blockLuma - yCenter);
                float4 guidedWeights = bilinearWeights / (1.0 + 420.0 * distance * distance + 18.0 * distance);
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
                float blend = saturate((lumaSpread-0.004)*28.0) *
                                     saturate((chromaContrast-0.002)*42.0);
                float meanY = dot(blockLuma,float4(0.25,0.25,0.25,0.25));
                float4 dy = blockLuma-meanY;
                float variance = dot(dy,dy);
                float2 meanUV = (c00+c10+c01+c11)*0.25;
                float2 covariance = dy.x*(c00-meanUV)+dy.y*(c10-meanUV)+dy.z*(c01-meanUV)+dy.w*(c11-meanUV);
                float2 slope = clamp(covariance/max(variance,0.0004),-2.0,2.0);
                float predictedY = dot(blockLuma,bilinearWeights);
                float2 regression = clamp(standard+slope*(yCenter-predictedY),minimum,maximum);
                float confidence = saturate((variance-0.001)*35.0) * saturate((chromaContrast-0.005)*25.0);
                float2 reconstructed = lerp(guided,regression,0.55*confidence);
                return clamp(lerp(standard,reconstructed,blend),minimum,maximum);
            }
            // Four neighbouring UV samples, positive weights only. Avoid the
            // regression extrapolation used by Ultra: poor capture edges must not
            // create invented saturated colours. Keep a little bilinear support
            // where the luma/chroma correlation is uncertain.
            float2 RepairNv12Chroma(int2 p, int2 size, float yCenter)
            {
                float2 pos = ChromaPosition(p);
                int2 q = int2(floor(pos));
                float2 f = frac(pos);
                float2 a = Nv12Chroma(q,size);
                float2 b = Nv12Chroma(q+int2(1,0),size);
                float2 c = Nv12Chroma(q+int2(0,1),size);
                float2 d = Nv12Chroma(q+int2(1,1),size);
                float4 w = float4((1-f.x)*(1-f.y),f.x*(1-f.y),(1-f.x)*f.y,f.x*f.y);
                float2 standard = a*w.x+b*w.y+c*w.z+d*w.w;
                float2 lo = min(min(a,b),min(c,d));
                float2 hi = max(max(a,b),max(c,d));
                float uvSpread = max(hi.x-lo.x,hi.y-lo.y);
                // The original confidence is exactly zero below this threshold.
                // No Y-block reads or regression weights are needed in flat chroma.
                [branch] if (uvSpread <= 0.008) return clamp(standard,lo,hi);
                float4 ly = float4(ChromaBlockLuma(q,size),ChromaBlockLuma(q+int2(1,0),size),
                    ChromaBlockLuma(q+int2(0,1),size),ChromaBlockLuma(q+int2(1,1),size));
                float spread = max(max(ly.x,ly.y),max(ly.z,ly.w))-min(min(ly.x,ly.y),min(ly.z,ly.w));
                [branch] if (spread <= 0.018) return clamp(standard,lo,hi);
                float4 delta = abs(ly-yCenter);
                float4 guided = w/(1.0+180.0*delta*delta+8.0*delta);
                float2 candidate = (a*guided.x+b*guided.y+c*guided.z+d*guided.w)/max(dot(guided,float4(1,1,1,1)),0.00001);
                float confidence = smoothstep(0.018,0.12,spread)*smoothstep(0.008,0.07,uvSpread);
                return clamp(lerp(standard,candidate,0.85*confidence),lo,hi);
            }
            float2 UltraNv12Chroma(int2 p, int2 size, float yCenter)
            {
                float2 pos = ChromaPosition(p);
                int2 baseC = int2(floor(pos + 0.5));
                float2 sumUV = 0, sumYUV = 0;
                float sumW = 0, sumY = 0, sumYY = 0;
                float2 lo = float2(1,1), hi = float2(0,0);
                [loop] for (int j=-2; j<=2; ++j)
                {
                    [loop] for (int i=-2; i<=2; ++i)
                    {
                        int2 q = clamp(baseC+int2(i,j),int2(0,0),size/2-1);
                        float2 uv = Nv12Chroma(q,size);
                        float y = ChromaBlockLuma(q,size);
                        float2 d = float2(q)-pos;
                        float spatial = exp2(-0.95*dot(d,d));
                        float dy = y-yCenter;
                        float w = spatial/(1.0+180.0*dy*dy);
                        sumW += w; sumY += y*w; sumYY += y*y*w;
                        sumUV += uv*w; sumYUV += y*uv*w;
                        if (abs(i)<=1 && abs(j)<=1) { lo=min(lo,uv); hi=max(hi,uv); }
                    }
                }
                float invW = 1.0/max(sumW,0.00001);
                float meanY = sumY*invW;
                float2 meanUV = sumUV*invW;
                float variance = max(0.0,sumYY*invW-meanY*meanY);
                float2 slope = clamp((sumYUV*invW-meanY*meanUV)/max(variance,0.0003),-2.5,2.5);
                float2 predicted = meanUV + slope*(yCenter-meanY);
                float confidence = smoothstep(0.0003,0.006,variance);
                float2 guided = LumaGuidedNv12Chroma(p,size,yCenter);
                return clamp(lerp(guided,predicted,0.9*confidence),lo,hi);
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
            float3 Pixel(int2 coordinate, bool baselineOnly)
            {
                int2 size = int2(Dimensions.xy);
                int2 p = clamp(coordinate, int2(0,0), size-1);
                if (Settings.y < 0.5 || Settings.y > 3.5) // NV12(R8) / P010(R16), Y puis UV
                {
                    float y = Frame.Load(int3(p,0)).r;
                    // Fast path: avoid computing the standard 2x2 neighbourhood
                    // when the user selected an advanced mode outside diagnostics.
                    if (!baselineOnly && ChromaCoordinates.z < 0.5)
                    {
                        if (PostOptions.x > 4.5)
                        {
                            float2 repaired = RepairNv12Chroma(p,size,y);
                            return DecodeYuv(float3(y,repaired.x,repaired.y));
                        }
                        if (PostOptions.x > 3.5)
                        {
                            float2 ultra = UltraNv12Chroma(p,size,y);
                            return DecodeYuv(float3(y,ultra.x,ultra.y));
                        }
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
                    if (!baselineOnly && ChromaCoordinates.z > 1.5)
                    {
                        float2 uvGuided = LumaGuidedNv12Chroma(p, size, y);
                        return saturate(8.0 * abs(
                            DecodeYuv(float3(y, uvGuided.x, uvGuided.y)) -
                            DecodeYuv(float3(y, uvStandard.x, uvStandard.y))));
                    }
                    if (!baselineOnly && ChromaCoordinates.z > 0.5)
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
                    float2 chroma = !baselineOnly && PostOptions.x > 0.5 && PostOptions.x < 4.5 ? AdvancedPackedChroma(p,size) : pair.ga;
                    return DecodeYuv(float3((p.x & 1) == 0 ? pair.r : pair.b, chroma.x, chroma.y));
                }
                if (Settings.y < 2.5) // RGB32/BGRA déjà décodé par MF
                    return Frame.Load(int3(p,0)).rgb;
                if (Settings.y < 3.5) // UYVY: U Y0 V Y1
                {
                    float4 pair = Frame.Load(int3(p.x/2,p.y,0));
                    float2 chroma = !baselineOnly && PostOptions.x > 0.5 && PostOptions.x < 4.5 ? AdvancedPackedChroma(p,size) : pair.rb;
                    return DecodeYuv(float3((p.x & 1) == 0 ? pair.g : pair.a, chroma.x, chroma.y));
                }
                return float3(0,0,0);
            }
            float4 ConvertPS(VertexOut input) : SV_Target
            {
                int2 p = clamp(int2(input.uv * Dimensions.xy), int2(0,0), int2(Dimensions.xy)-1);
                return float4(Pixel(p,false), 1);
            }
            float3 RestoreRead(int2 p)
            {
                return Converted.Load(int3(clamp(p,int2(0,0),int2(Dimensions.xy)-1),0)).rgb;
            }
            float RestoreDistance(float3 a, float3 b)
            {
                float3 d = abs(a-b);
                return max(d.r,max(d.g,d.b));
            }
            // Detect step discontinuities between locally smooth regions. No fixed codec grid:
            // a low-cost capture device may scale or re-compress before delivering NV12.
            float3 BlockCorrection(float3 p2, float3 p1, float3 q1, float3 q2, float strength)
            {
                float jump = RestoreDistance(p1,q1);
                float side = max(RestoreDistance(p2,p1),RestoreDistance(q1,q2));
                float limit = lerp(0.035,0.18,strength);
                float flat = 1.0-smoothstep(0.012,0.055,side);
                float stepMask = smoothstep(0.008,0.024,jump) * (1.0-smoothstep(limit*0.65,limit,jump));
                float contrastMask = saturate((jump-side*1.6)*32.0);
                return (q1-p1)*(0.42*strength*flat*stepMask*contrastMask);
            }
            // Work in Y' and signed colour residuals. Changing a residual does
            // not intentionally change luminance; final gamut clipping may do so.
            float RepairBlock(float p2, float p1, float q1, float q2, float strength)
            {
                float jump=abs(p1-q1), side=max(abs(p2-p1),abs(q1-q2));
                float limit=lerp(0.035,0.14,strength);
                float mask=(1-smoothstep(0.012,0.055,side))*smoothstep(0.008,0.024,jump)*
                    (1-smoothstep(limit*0.65,limit,jump))*saturate((jump-side*1.6)*32.0);
                return (q1-p1)*0.42*strength*mask;
            }
            float RepairY(float3 rgb) { return dot(rgb, Settings.z < 0.5 ? float3(0.2126,0.7152,0.0722) : float3(0.299,0.587,0.114)); }
            float3 RepairResidual(float3 rgb) { return rgb-RepairY(rgb); }
            float RepairWeight(float dy, float dc, float yLimit, float cLimit)
            {
                float a = saturate(1.0-dy/yLimit);
                float b = saturate(1.0-dc/cLimit);
                return a*a*b*b;
            }
            float3 RepairSignal(int2 p)
            {
                float3 original = RestoreRead(p);
                float3 l=RestoreRead(p+int2(-1,0)), r=RestoreRead(p+int2(1,0));
                float3 t=RestoreRead(p+int2(0,-1)), b=RestoreRead(p+int2(0,1));
                float y=RepairY(original), yl=RepairY(l), yr=RepairY(r), yt=RepairY(t), yb=RepairY(b);
                float baseY=y;
                float3 uv=original-baseY;
                float noise=ChromaCoordinates.w, block=RestorationOptions.x, halo=RestorationOptions.y;
                float deband=PostOptions.y;
                float localRange=max(max(abs(yl-y),abs(yr-y)),max(abs(yt-y),abs(yb-y)));
                // Weak discontinuities between locally smooth sides: apply a
                // small bounded correction. Strong text edges remain untouched.
                if (block>0.001 || halo>0.001 || deband>0.001)
                {
                    float yl2=RepairY(RestoreRead(p+int2(-2,0))), yr2=RepairY(RestoreRead(p+int2(2,0)));
                    float yt2=RepairY(RestoreRead(p+int2(0,-2))), yb2=RepairY(RestoreRead(p+int2(0,2)));
                    if (block>0.001)
                    {
                        float correction=0;
                        correction-=RepairBlock(yl2,yl,y,yr,block);
                        correction-=RepairBlock(yr2,yr,y,yl,block);
                        correction-=RepairBlock(yt2,yt,y,yb,block);
                        correction-=RepairBlock(yb2,yb,y,yt,block);
                        y+=clamp(correction,-0.025*block,0.025*block);
                    }
                    if (halo>0.001)
                    {
                        float bx=clamp(y,min(yl,yr),max(yl,yr));
                        float by=clamp(y,min(yt,yb),max(yt,yb));
                        float wx=(1-smoothstep(0.025,0.10,abs(bx-y)))*(1-smoothstep(0.035,0.15,abs(yl2-yr2)));
                        float wy=(1-smoothstep(0.025,0.10,abs(by-y)))*(1-smoothstep(0.035,0.15,abs(yt2-yb2)));
                        y+=clamp(0.5*halo*((bx-y)*wx+(by-y)*wy),-0.035*halo,0.035*halo);
                    }
                    if (deband>0.001)
                    {
                        float flat=1-smoothstep(0.008,0.055,localRange);
                        float mean=(baseY*2+yl2+yr2+yt2+yb2)/6.0;
                        y=lerp(y,mean,0.6*deband*flat);
                    }
                }
                if (noise>0.001)
                {
                    // Bilateral 3x3 on the immutable decoded texture. Luma has
                    // a tighter threshold; chroma gets stronger cleanup but
                    // cannot cross an obvious colour or luma boundary.
                    float sumY=0, sumYW=0;
                    float3 sumC=0; float sumCW=0;
                    [unroll] for(int j=-1;j<=1;j++)
                    {
                        [unroll] for(int i=-1;i<=1;i++)
                        {
                            if (i!=0 || j!=0)
                            {
                                float3 v = i==0 ? (j<0 ? t : b) : j==0 ? (i<0 ? l : r) : RestoreRead(p+int2(i,j));
                                float vy=RepairY(v); float3 vc=v-vy;
                                float dy=abs(vy-baseY), dc=RestoreDistance(vc,uv);
                                float spatial=(i!=0 && j!=0)?0.65:1.0;
                                float yw=spatial*RepairWeight(dy,dc,lerp(0.028,0.09,noise),0.11);
                                float cw=spatial*RepairWeight(dy,dc,0.075,lerp(0.06,0.20,noise));
                                sumY+=vy*yw; sumYW+=yw; sumC+=vc*cw; sumCW+=cw;
                            }
                        }
                    }
                    float flat=1.0-0.8*smoothstep(0.045,0.20,localRange);
                    float targetY=(baseY*2.0+sumY)/(2.0+sumYW);
                    float3 targetC=(uv+sumC)/(1.0+sumCW);
                    y+=noise*0.60*flat*clamp(targetY-baseY,-0.035,0.035);
                    uv=lerp(uv,targetC,noise*0.90);
                }
                return saturate(y+uv);
            }
            float4 RestorePS(VertexOut input) : SV_Target
            {
                int2 p = clamp(int2(input.uv*Dimensions.xy),int2(0,0),int2(Dimensions.xy)-1);
                if (PostOptions.x > 4.5) return float4(RepairSignal(p),1);
                float3 original = RestoreRead(p);
                float3 c = original;
                float3 l = RestoreRead(p+int2(-1,0)), r = RestoreRead(p+int2(1,0));
                float3 t = RestoreRead(p+int2(0,-1)), b = RestoreRead(p+int2(0,1));
                float deblock = RestorationOptions.x, dering = RestorationOptions.y;
                float amount = ChromaCoordinates.w;
                if (deblock > 0.001 || PostOptions.y > 0.001 || dering > 0.001)
                {
                    float3 l2 = RestoreRead(p+int2(-2,0)), r2 = RestoreRead(p+int2(2,0));
                    float3 t2 = RestoreRead(p+int2(0,-2)), b2 = RestoreRead(p+int2(0,2));
                    if (deblock > 0.001)
                    {
                        c += BlockCorrection(l2,l,original,r,deblock)*-1.0;
                        c += BlockCorrection(r2,r,original,l,deblock)*-1.0;
                        c += BlockCorrection(t2,t,original,b,deblock)*-1.0;
                        c += BlockCorrection(b2,b,original,t,deblock)*-1.0;
                    }
                    if (dering > 0.001)
                    {
                        // Bound a weak excursion between opposing neighbours. Protect
                        // large isolated highlights and real black/white detail.
                        float3 bx = clamp(c,min(l,r),max(l,r));
                        float3 by = clamp(c,min(t,b),max(t,b));
                        float dx = RestoreDistance(c,bx), dy = RestoreDistance(c,by);
                        float tx = (1.0-smoothstep(0.025,0.11,dx)) * (1.0-smoothstep(0.045,0.20,RestoreDistance(l2,r2)));
                        float ty = (1.0-smoothstep(0.025,0.11,dy)) * (1.0-smoothstep(0.045,0.20,RestoreDistance(t2,b2)));
                        c += ((bx-c)*tx + (by-c)*ty)*0.45*dering;
                    }
                    if (PostOptions.y > 0.001)
                    {
                        float edge = max(max(RestoreDistance(original,l2),RestoreDistance(original,r2)),max(RestoreDistance(original,t2),RestoreDistance(original,b2)));
                        float threshold = lerp(4.0/255.0,28.0/255.0,PostOptions.y);
                        float flatWeight = 1.0-smoothstep(threshold*0.4,threshold,edge);
                        c = lerp(c,(original*2+l2+r2+t2+b2)/6.0,flatWeight*PostOptions.y);
                    }
                }
                if (amount > 0.001)
                {
                    // Bilateral 3x3 with a range threshold scaled by the slider.
                    // Diagonal samples help suppress checkerboard noise, not just cross-shaped noise.
                    float threshold = lerp(0.035,0.20,amount);
                    float4 axialW = saturate(1.0-float4(RestoreDistance(original,l),RestoreDistance(original,r),RestoreDistance(original,t),RestoreDistance(original,b))/threshold);
                    axialW *= axialW;
                    float3 sum = c*2.0+l*axialW.x+r*axialW.y+t*axialW.z+b*axialW.w;
                    float weight = 2.0+dot(axialW,float4(1,1,1,1));
                    [unroll] for (int j=-1;j<=1;j+=2)
                    {
                        [unroll] for (int i=-1;i<=1;i+=2)
                        {
                            float3 v = RestoreRead(p+int2(i,j));
                            float w = saturate(1.0-RestoreDistance(original,v)/threshold);
                            w = w*w*0.65;
                            sum += v*w; weight += w;
                        }
                    }
                    c = lerp(c,sum/weight,amount);
                }
                if (PostOptions.y > 0.001)
                {
                    float noise = frac(52.9829189*frac(dot(float2(p),float2(0.06711056,0.00583715))));
                    c += (noise-0.5)*(1.0/255.0)*PostOptions.y;
                }
                return float4(saturate(c),1);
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
                float gx = wx.y+wx.z, gy = wy.y+wy.z;
                float3 ox = float3(-1,wx.z/max(gx,0.00001),2);
                float3 oy = float3(-1,wy.z/max(gy,0.00001),2);
                float3 sx = float3(wx.x,gx,wx.w), sy = float3(wy.x,gy,wy.w);
                float3 sum = float3(0,0,0);
                [unroll] for (int j = 0; j < 3; ++j)
                {
                    [unroll] for (int i = 0; i < 3; ++i)
                    {
                        float2 sampleUv = (cell + float2(ox[i],oy[j]) + 0.5) / Dimensions.xy;
                        sum += Converted.SampleLevel(LinearSample, sampleUv, 0).rgb * sx[i] * sy[j];
                    }
                }
                float3 a = Converted.SampleLevel(LinearSample, (cell + float2(0.5,0.5)) / Dimensions.xy, 0).rgb;
                float3 b = Converted.SampleLevel(LinearSample, (cell + float2(1.5,0.5)) / Dimensions.xy, 0).rgb;
                float3 c = Converted.SampleLevel(LinearSample, (cell + float2(0.5,1.5)) / Dimensions.xy, 0).rgb;
                float3 d = Converted.SampleLevel(LinearSample, (cell + float2(1.5,1.5)) / Dimensions.xy, 0).rgb;
                return clamp(sum, min(min(a,b),min(c,d)), max(max(a,b),max(c,d)));
            }
            float3 EdgeDirectedScale(float2 uv)
            {
                float2 pos = uv*Dimensions.xy-0.5;
                float2 cell = floor(pos), f = frac(pos);
                float3 a = Converted.SampleLevel(LinearSample,(cell+float2(0.5,0.5))/Dimensions.xy,0).rgb;
                float3 b = Converted.SampleLevel(LinearSample,(cell+float2(1.5,0.5))/Dimensions.xy,0).rgb;
                float3 c = Converted.SampleLevel(LinearSample,(cell+float2(0.5,1.5))/Dimensions.xy,0).rgb;
                float3 d = Converted.SampleLevel(LinearSample,(cell+float2(1.5,1.5))/Dimensions.xy,0).rgb;
                float ad = RestoreDistance(a,d), bc = RestoreDistance(b,c);
                float3 alongAD = f.x>f.y ? a+(b-a)*f.x+(d-b)*f.y : a+(c-a)*f.y+(d-c)*f.x;
                float3 alongBC = f.x+f.y<1.0 ? a+(b-a)*f.x+(c-a)*f.y : d+(c-d)*(1.0-f.x)+(b-d)*(1.0-f.y);
                float edge = max(ad,bc);
                float confidence = smoothstep(0.035,0.22,edge)*smoothstep(0.015,0.18,abs(ad-bc));
                return lerp(UpscaleCatmullRom(uv), ad<bc ? alongAD : alongBC,confidence*0.85);
            }
            float3 AreaDownscale(float2 uv)
            {
                // Four bilinear taps approximate an area footprint; never blur
                // the axis that is not actually being reduced.
                float2 ratio = Dimensions.xy / max(Presentation.zw,float2(1,1));
                float2 offset = min(max(ratio-1.0,0.0),4.0)*0.25/Dimensions.xy;
                return (Converted.SampleLevel(LinearSample,uv+float2(-offset.x,-offset.y),0).rgb+
                        Converted.SampleLevel(LinearSample,uv+float2( offset.x,-offset.y),0).rgb+
                        Converted.SampleLevel(LinearSample,uv+float2(-offset.x, offset.y),0).rgb+
                        Converted.SampleLevel(LinearSample,uv+float2( offset.x, offset.y),0).rgb)*0.25;
            }
            float3 ReconSample(float2 uv)
            {
                return Converted.SampleLevel(LinearSample,uv,0).rgb;
            }
            float ReconLuma(float3 c) { return dot(c,float3(0.2126,0.7152,0.0722)); }
            float2 ReconGradient(float2 uv,float2 px)
            {
                return float2(ReconLuma(ReconSample(uv+float2(px.x,0)))-ReconLuma(ReconSample(uv-float2(px.x,0))),
                              ReconLuma(ReconSample(uv+float2(0,px.y)))-ReconLuma(ReconSample(uv-float2(0,px.y))));
            }
            float3 ReconstructUltra(float2 uv)
            {
                float2 px = 1.0/Dimensions.xy;
                float extreme = step(1.5,RestorationOptions.w);
                float3 baseRgb = UpscaleCatmullRom(uv);
                // A local structure tensor stabilizes edge orientation over several pixels.
                float2 g = ReconGradient(uv,px);
                float3 tensor = float3(g.x*g.x,g.x*g.y,g.y*g.y)*2.0;
                [unroll] for (int j=-1;j<=1;j+=2)
                {
                    [unroll] for (int i=-1;i<=1;i+=2)
                    {
                        float2 h = ReconGradient(uv+float2(i,j)*px,px);
                        tensor += float3(h.x*h.x,h.x*h.y,h.y*h.y);
                    }
                }
                float trace = tensor.x+tensor.z;
                float coherence = length(float2(tensor.x-tensor.z,2.0*tensor.y))/max(trace,0.00001);
                float angle = 0.5*atan2(2.0*tensor.y,tensor.x-tensor.z+0.000001);
                float2 normal = float2(cos(angle),sin(angle));
                float2 tangent = float2(-normal.y,normal.x);
                float diagonal = abs(2.0*normal.x*normal.y);
                float edge = smoothstep(0.002,0.075,trace)*smoothstep(0.20,0.80,coherence);
                // Reconstruct edge coverage with a long tangent footprint and a narrow
                // normal footprint. Straight horizontal/vertical UI strokes are protected.
                float3 acc = 0; float total = 0;
                [loop] for (int k=-3;k<=3;++k)
                {
                    [unroll] for (int n=-1;n<=1;++n)
                    {
                        float2 offset = tangent*(k*lerp(0.72,1.05,extreme)) + normal*(n*lerp(0.30,0.48,extreme));
                        float w = exp2(-0.28*k*k-1.6*n*n);
                        acc += ReconSample(uv+offset*px)*w; total+=w;
                    }
                }
                float3 reconstructed = acc/max(total,0.001);
                float blend = edge*lerp(0.15,lerp(0.90,1.0,extreme),smoothstep(0.12,0.85,diagonal));
                float3 c = lerp(baseRgb,reconstructed,blend);
                // Area sampling when reducing the source, to avoid excessive aliasing.
                float2 ratio = Dimensions.xy/max(Presentation.zw,float2(1,1));
                float reduce = saturate((max(ratio.x,ratio.y)-1.0)*0.8);
                c = lerp(c,AreaDownscale(uv),reduce);
                // Multiscale luminance contrast restoration, independent of the legacy
                // sharpen slider. Limit edge overshoot and avoid sharpening the AA result.
                float fine = ReconLuma(baseRgb)-0.25*(ReconLuma(ReconSample(uv+float2(px.x,0)))+ReconLuma(ReconSample(uv-float2(px.x,0)))+ReconLuma(ReconSample(uv+float2(0,px.y)))+ReconLuma(ReconSample(uv-float2(0,px.y))));
                float broad = ReconLuma(baseRgb)-0.25*(ReconLuma(ReconSample(uv+float2(2*px.x,0)))+ReconLuma(ReconSample(uv-float2(2*px.x,0)))+ReconLuma(ReconSample(uv+float2(0,2*px.y)))+ReconLuma(ReconSample(uv-float2(0,2*px.y))));
                float detail = fine*lerp(0.65,1.15,extreme)+broad*lerp(0.20,0.40,extreme);
                detail *= (1.0-lerp(0.88,0.25,extreme)*blend)*lerp(smoothstep(0.003,0.020,abs(detail)),1.0,extreme)*(1.0-reduce);
                detail *= lerp(1.0,2.4,extreme);
                float limit = lerp(0.10,0.24,extreme);
                return saturate(c+clamp(detail,-limit,limit));
            }
            float4 PS(VertexOut input) : SV_Target
            {
                float2 texel = 1.0 / Dimensions.xy;
                float3 c;
                if (PostOptions.z > 3.5) c = ReconstructUltra(input.uv);
                else if (PostOptions.z > 2.5) c = AreaDownscale(input.uv);
                else if (PostOptions.z > 1.5) c = EdgeDirectedScale(input.uv);
                else if (PostOptions.z > 0.5) c = UpscaleCatmullRom(input.uv);
                else c = Converted.Sample(LinearSample,input.uv).rgb;
                // Postprocess order is native chroma/YUV decode + restoration,
                // optional native AA, output upscaling, sharpening, interpolation.
                if (abs(Settings.x) > 0.001)
                {
                    float3 sr=Converted.Sample(LinearSample, input.uv + float2(texel.x,0)).rgb;
                    float3 sl=Converted.Sample(LinearSample, input.uv - float2(texel.x,0)).rgb;
                    float3 sb=Converted.Sample(LinearSample, input.uv + float2(0,texel.y)).rgb;
                    float3 st=Converted.Sample(LinearSample, input.uv - float2(0,texel.y)).rgb;
                    float3 surround=(sr+sl+sb+st)*0.25;
                    if (Settings.x < 0.0)
                        c = lerp(c, surround, saturate(-Settings.x));
                    else
                        {
                        float detail = dot(c-surround,float3(0.2126,0.7152,0.0722));
                        if (PostOptions.x > 4.5)
                        {
                            // Moderate luma-only boost on the repaired image,
                            // with a noise floor and local range guard.
                            float center=RepairY(Converted.Sample(LinearSample,input.uv).rgb);
                            float yl=RepairY(sl);
                            float yr=RepairY(sr);
                            float yt=RepairY(st);
                            float yb=RepairY(sb);
                            float lo=min(center,min(min(yl,yr),min(yt,yb)));
                            float hi=max(center,max(max(yl,yr),max(yt,yb)));
                            float localDetail=center-0.25*(yl+yr+yt+yb);
                            float amount=localDetail*min(Settings.x,0.65)*smoothstep(0.006,0.025,abs(localDetail));
                            float baseY=RepairY(c);
                            float target=clamp(baseY+clamp(amount,-0.025,0.025),min(lo,baseY),max(hi,baseY));
                            c=saturate(c+(target-baseY));
                            return float4(c,1);
                        }
                        float gain = Settings.x * smoothstep(0.002,0.018,abs(detail)) * (1.0-0.55*smoothstep(0.07,0.24,abs(detail)));
                        c = saturate(c + clamp(detail*gain,-0.075,0.075));
                    }
                }
                if (ChromaCoordinates.z > 0.5 && ChromaCoordinates.z < 1.5 && PostOptions.w < 0.001 &&
                    abs(input.uv.x-0.5) < 1.5/Dimensions.z)
                    c = float3(1.0,1.0,0.0); // yellow divider, only in split diagnostic
                return float4(c,1);
            }
            // Spatial reconstruction only: no temporal history or extra queued frame.
            float LanczosWeight(float x)
            {
                x=abs(x);
                if(x<0.0001) return 1.0;
                if(x>=2.0) return 0.0;
                float p=3.14159265*x;
                return sin(p)*sin(p*0.5)/(p*p*0.5);
            }
            float3 SuperLanczos(float2 uv)
            {
                float2 pos=uv*Dimensions.xy-0.5, cell=floor(pos), f=frac(pos);
                float3 sum=0; float total=0;
                [unroll] for(int j=-1;j<=2;j++)
                {
                    [unroll] for(int i=-1;i<=2;i++)
                    {
                        float w=LanczosWeight(i-f.x)*LanczosWeight(j-f.y);
                        sum+=Converted.SampleLevel(LinearSample,(cell+float2(i,j)+0.5)/Dimensions.xy,0).rgb*w;
                        total+=w;
                    }
                }
                float3 a=Converted.SampleLevel(LinearSample,(cell+float2(0.5,0.5))/Dimensions.xy,0).rgb;
                float3 b=Converted.SampleLevel(LinearSample,(cell+float2(1.5,0.5))/Dimensions.xy,0).rgb;
                float3 c=Converted.SampleLevel(LinearSample,(cell+float2(0.5,1.5))/Dimensions.xy,0).rgb;
                float3 d=Converted.SampleLevel(LinearSample,(cell+float2(1.5,1.5))/Dimensions.xy,0).rgb;
                return clamp(sum/max(total,0.0001),min(min(a,b),min(c,d)),max(max(a,b),max(c,d)));
            }
            float4 SuperReconstructPS(VertexOut input) : SV_Target
            {
                float3 c;
                if(PostOptions.z>3.5) c=SuperLanczos(input.uv);
                else if(PostOptions.z>1.5) c=EdgeDirectedScale(input.uv);
                else c=UpscaleCatmullRom(input.uv);
                return float4(saturate(c),1);
            }
            Texture2D<float4> SuperImage : register(t9);
            float3 SuperArea(float2 uv,float2 footprint,float2 ratio)
            {
                // For an aligned 2:1 resolve, the old four bilinear taps along
                // each axis have effective weights (1,7,7,1)/16. Two bilinear
                // taps at +/- 5/8 source texel reproduce those same weights.
                // Keep the original kernel for fractional viewport origins or ratios.
                [branch] if (all(ratio == float2(2,2)) && all(Presentation.xy == floor(Presentation.xy)))
                {
                    float2 d = footprint * 0.3125;
                    return (SuperImage.SampleLevel(LinearSample,uv+float2(-d.x,-d.y),0).rgb +
                            SuperImage.SampleLevel(LinearSample,uv+float2( d.x,-d.y),0).rgb +
                            SuperImage.SampleLevel(LinearSample,uv+float2(-d.x, d.y),0).rgb +
                            SuperImage.SampleLevel(LinearSample,uv+float2( d.x, d.y),0).rgb)*0.25;
                }
                // Zero footprint on one axis previously repeated each tap four times.
                [branch] if (footprint.x == 0 || footprint.y == 0)
                {
                    float3 lineAccum=0;
                    [unroll] for(int k=0;k<4;k++)
                        lineAccum+=SuperImage.SampleLevel(LinearSample,uv+(k-1.5)*footprint*0.25,0).rgb;
                    return lineAccum*0.25;
                }
                // Original 4x4 quadrature for all other sizes.
                float3 sum=0;
                [unroll] for(int j=0;j<4;j++)
                {
                    [unroll] for(int i=0;i<4;i++)
                        sum+=SuperImage.SampleLevel(LinearSample,uv+(float2(i,j)-1.5)*footprint*0.25,0).rgb;
                }
                return sum/16.0;
            }
            float4 SuperResolvePS(VertexOut input) : SV_Target
            {
                uint w,h; SuperImage.GetDimensions(w,h);
                float2 outSize=max(Presentation.zw,float2(1,1));
                float2 ratio=float2(w,h)/outSize;
                // At a 1:1 presentation, sample the actual reconstructed texel.
                float2 footprint=step(float2(1.01,1.01),ratio)/outSize;
                float2 uv=input.uv;
                float3 c=any(ratio>1.01) ? SuperArea(uv,footprint,ratio) : SuperImage.SampleLevel(LinearSample,uv,0).rgb;
                if(abs(Settings.x)>0.001)
                {
                    float2 p=1.0/outSize;
                    float3 l=SuperImage.SampleLevel(LinearSample,uv-float2(p.x,0),0).rgb;
                    float3 r=SuperImage.SampleLevel(LinearSample,uv+float2(p.x,0),0).rgb;
                    float3 t=SuperImage.SampleLevel(LinearSample,uv-float2(0,p.y),0).rgb;
                    float3 b=SuperImage.SampleLevel(LinearSample,uv+float2(0,p.y),0).rgb;
                    float3 avg=(l+r+t+b)*0.25;
                    if(Settings.x<0) c=lerp(c,avg,saturate(-Settings.x));
                    else
                    {
                        float y=RepairY(c), detail=y-RepairY(avg);
                        float lo=min(y,min(min(RepairY(l),RepairY(r)),min(RepairY(t),RepairY(b))));
                        float hi=max(y,max(max(RepairY(l),RepairY(r)),max(RepairY(t),RepairY(b))));
                        float delta=clamp(detail*Settings.x*smoothstep(0.004,0.025,abs(detail)),-0.05,0.05);
                        c+=clamp(y+delta,lo,hi)-y;
                    }
                }
                return float4(saturate(c),1);
            }
            Texture2D<float4> ComparedOutput : register(t7);
            Texture2D<float4> GainReference : register(t8);
            float4 ComparePS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                bool leftHalf = uv.x < 0.5;
                if (RestorationOptions.z > 5.5 && RestorationOptions.z < 6.5) return float4(1,0,0,1);
                if (RestorationOptions.z > 4.5 && RestorationOptions.z < 5.5)
                {
                    // Each half shows precisely the same central crop at 2x scale.
                    uv = float2(0.375 + frac(input.uv.x*2.0)*0.25, 0.25+input.uv.y*0.5);
                }
                float2 outUV = (Presentation.xy+uv*Presentation.zw)/Dimensions.zw;
                float3 processed = ComparedOutput.SampleLevel(LinearSample,outUV,0).rgb;
                // IDs 11..510 encode gain 1..500. Signed extrapolation, not brightness.
                // The independent reference uses identical FP16 decode and bilinear sampling.
                if (RestorationOptions.z >= 11.0)
                {
                    float gain = clamp(RestorationOptions.z - 10.0,1.0,500.0);
                    if (gain <= 1.0) return float4(saturate(processed),1);
                    float3 reference = GainReference.SampleLevel(LinearSample,uv,0).rgb;
                    return float4(saturate(reference + (processed-reference)*gain),1);
                }
                if (RestorationOptions.z > 6.5 && RestorationOptions.z < 7.5) return float4(1.0-processed,1);
                if (RestorationOptions.z > 7.5 && RestorationOptions.z < 8.5)
                {
                    float3 blur = 0;
                    float2 lo = (Presentation.xy+0.5)/Dimensions.zw;
                    float2 hi = (Presentation.xy+Presentation.zw-0.5)/Dimensions.zw;
                    [loop] for (int j=-4;j<=4;j++)
                        [loop] for (int i=-4;i<=4;i++)
                            blur += ComparedOutput.SampleLevel(LinearSample,clamp(outUV+float2(i,j)*5.0/Dimensions.zw,lo,hi),0).rgb;
                    return float4(blur/81.0,1);
                }
                if (RestorationOptions.z > 9.5) { float gray = dot(processed,float3(0.2126,0.7152,0.0722)); return float4(gray,gray,gray,1); }
                // These modes have a separately decoded, FP16 reference. Other
                // diagnostics return above without sampling this resource.
                float3 baselineRgb = GainReference.SampleLevel(LinearSample,uv,0).rgb;
                if (RestorationOptions.z > 8.5 && RestorationOptions.z < 9.5)
                    return float4(saturate(abs(processed-baselineRgb)*32.0),1);
                if (RestorationOptions.z > 3.5 && RestorationOptions.z < 4.5)
                    return float4(saturate(abs(processed-baselineRgb)*8.0),1);
                if (abs(input.uv.x-0.5)<1.5/max(Presentation.z,1.0)) return float4(1,1,0,1);
                return float4(leftHalf ? baselineRgb : processed,1);
            }
            // Contrast-adaptive 5-tap output-resolution sharpener, conceptually
            // similar to RCAS. Not an exact AMD FidelityFX implementation.
            Texture2D<float4> Upscaled : register(t6);
            float4 AdaptiveSharpenPS(VertexOut input) : SV_Target
            {
                float2 uv = input.uv;
                float2 p = 1.0 / Dimensions.zw;
                float2 lower = (Presentation.xy+0.5)/Dimensions.zw;
                float2 upper = (Presentation.xy+Presentation.zw-0.5)/Dimensions.zw;
                float3 c = Upscaled.SampleLevel(LinearSample,uv,0).rgb;
                if (any(input.position.xy < Presentation.xy) || any(input.position.xy >= Presentation.xy+Presentation.zw))
                    return float4(0,0,0,1);
                float3 n = Upscaled.SampleLevel(LinearSample, clamp(uv-float2(0,p.y),lower,upper),0).rgb;
                float3 s = Upscaled.SampleLevel(LinearSample, clamp(uv+float2(0,p.y),lower,upper),0).rgb;
                float3 e = Upscaled.SampleLevel(LinearSample, clamp(uv+float2(p.x,0),lower,upper),0).rgb;
                float3 w = Upscaled.SampleLevel(LinearSample, clamp(uv-float2(p.x,0),lower,upper),0).rgb;
                float3 mn = min(c,min(min(n,s),min(e,w)));
                float3 mx = max(c,max(max(n,s),max(e,w)));
                float localRange = max(max(mx.r-mn.r,mx.g-mn.g),mx.b-mn.b);
                float localLight = dot(c,float3(0.2126,0.7152,0.0722));
                float noiseLimit = smoothstep(0.008,0.040,localRange);
                float edgeLimit = 1.0 - 0.50*saturate((localRange-0.22)*2.5);
                float gain = PostOptions.w * noiseLimit * edgeLimit;
                float detail = dot(4.0*c-n-s-e-w,float3(0.2126,0.7152,0.0722));
                float3 candidate = c + clamp(detail*gain,-0.07,0.07);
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
            _chromaDebugView = Math.Max(0, Math.Min(AppConfig.MaxVideoDiagnostic, chromaDebugView));
            // An A/B measurement must isolate chroma reconstruction from other
            // filters, without modifying the user's saved profile.
            _gpuEnhancementsEnabled = profile.GpuEnhancementsEnabled && (_chromaDebugView == 0 || FullPipelineDiagnostic);
            _superScaleMode = !_gpuEnhancementsEnabled ? 0 :
                string.Equals(profile.UpscalingFilter, "SuperCatmull2", StringComparison.OrdinalIgnoreCase) ? 1 :
                string.Equals(profile.UpscalingFilter, "SuperEdge133", StringComparison.OrdinalIgnoreCase) ? 2 :
                string.Equals(profile.UpscalingFilter, "SuperEdge2", StringComparison.OrdinalIgnoreCase) ? 3 :
                string.Equals(profile.UpscalingFilter, "SuperLanczos2", StringComparison.OrdinalIgnoreCase) ? 4 : 0;
            _highQualityUpscale = _gpuEnhancementsEnabled &&
                !string.Equals(profile.UpscalingFilter, "Bilinear", StringComparison.OrdinalIgnoreCase);
            _reconstructionLevel = !_gpuEnhancementsEnabled ? 0 :
                string.Equals(profile.UpscalingFilter, "ReconstructionExtreme", StringComparison.OrdinalIgnoreCase) ? 2 :
                string.Equals(profile.UpscalingFilter, "ReconstructionUltra", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            _edgeDirectedUpscale = _gpuEnhancementsEnabled &&
                string.Equals(profile.UpscalingFilter, "EdgeDirected", StringComparison.OrdinalIgnoreCase);
            _useAdaptiveSharp = _gpuEnhancementsEnabled && _superScaleMode == 0 &&
                (string.Equals(profile.UpscalingFilter, "AdaptiveSharp", StringComparison.OrdinalIgnoreCase) ||
                 (!string.Equals(profile.ChromaUpsamplingMode, "ChromaRepair", StringComparison.OrdinalIgnoreCase) && profile.SharpenEnabled && profile.SharpenAmount > 0));
            _antiAliasingMode = !_gpuEnhancementsEnabled ? "Off" :
                string.Equals(profile.AntiAliasingMode, "FXAA", StringComparison.OrdinalIgnoreCase) ? "FXAA" :
                string.Equals(profile.AntiAliasingMode, "SMAA", StringComparison.OrdinalIgnoreCase) ? "SMAA" : "Off";
            _chromaMode = !_gpuEnhancementsEnabled ? 0 :
                string.Equals(profile.ChromaUpsamplingMode, "ChromaRepair", StringComparison.OrdinalIgnoreCase) ? 5 :
                string.Equals(profile.ChromaUpsamplingMode, "ChromaUltra", StringComparison.OrdinalIgnoreCase) ? 4 :
                string.Equals(profile.ChromaUpsamplingMode, "Bicubic", StringComparison.OrdinalIgnoreCase) ? 1 :
                string.Equals(profile.ChromaUpsamplingMode, "Adaptive", StringComparison.OrdinalIgnoreCase) ? 2 :
                string.Equals(profile.ChromaUpsamplingMode, "LumaGuided", StringComparison.OrdinalIgnoreCase) ? 3 : 0;
            _debandAmount = _gpuEnhancementsEnabled && profile.DebandEnabled ?
                Math.Max(0, Math.Min(100, profile.DebandStrength)) / 100f : 0f;
            _restorationAmount = _gpuEnhancementsEnabled ? Math.Max(0, Math.Min(100, profile.RestorationStrength)) / 100f : 0f;
            _deblockAmount = _gpuEnhancementsEnabled ? Math.Max(0, Math.Min(100, profile.DeblockStrength)) / 100f : 0f;
            _deringAmount = _gpuEnhancementsEnabled ? Math.Max(0, Math.Min(100, profile.DeringStrength)) / 100f : 0f;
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
                    (_reconstructionLevel > 0 ? "Reconstruction level " + _reconstructionLevel : _highQualityUpscale ? "Catmull-Rom" : "Bilinear") +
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

        private void CalculatePresentationViewport()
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
        }
        private void SetPresentationViewport(SharpDX.Direct3D11.DeviceContext context, RenderTargetView target)
        {
            if (_presentationX > 0.5f || _presentationY > 0.5f)
                context.ClearRenderTargetView(target, new SharpDX.Mathematics.Interop.RawColor4(0, 0, 0, 1));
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
                ArraySize = 1, MipLevels = 1, Format = NeedsDiagnosticReference || UseRestoration || _superScaleMode > 0 || _reconstructionLevel > 0 || _chromaMode >= 4 || _antiAliasingMode != "Off" || _inputMode == 4 ? DxgiFormat.R16G16B16A16_Float : DxgiFormat.B8G8R8A8_UNorm,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None, Usage = D3DResourceUsage.Default,
                SampleDescription = new SampleDescription(1, 0)
            });
            _convertedRtv = new RenderTargetView(_device, _convertedTexture);
            _convertedSrv = new ShaderResourceView(_device, _convertedTexture);
            if (NeedsDiagnosticReference)
            {
                // Both native paths have the same FP16 storage precision.
                _gainReferenceTexture = new Texture2D(_device, _convertedTexture.Description);
                _gainReferenceRtv = new RenderTargetView(_device, _gainReferenceTexture);
                _gainReferenceSrv = new ShaderResourceView(_device, _gainReferenceTexture);
            }
            if (UseRestoration)
            {
                _restoreTexture = new Texture2D(_device, new Texture2DDescription
                {
                    Width = _sourceWidth, Height = _sourceHeight, ArraySize = 1, MipLevels = 1,
                    Format = DxgiFormat.R16G16B16A16_Float, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                    CpuAccessFlags = CpuAccessFlags.None, Usage = D3DResourceUsage.Default,
                    SampleDescription = new SampleDescription(1, 0)
                });
                _restoreRtv = new RenderTargetView(_device, _restoreTexture);
                _restoreSrv = new ShaderResourceView(_device, _restoreTexture);
                using (var code = ShaderBytecode.Compile(Hlsl, "RestorePS", "ps_4_0").Bytecode)
                    _restoreShader = new PixelShader(_device, code);
            }
            if (_superScaleMode > 0) CreateSuperTarget();
            if (_useAdaptiveSharp) CreateAdaptiveSharpTarget();
            if (FullPipelineDiagnostic) CreateComparisonTarget();
            if (_interpolateFrames) CreateInterpolationTargets();

            // Textures supplémentaires créées UNIQUEMENT si un filtre est sélectionné.
            // En Off, aucun coût GPU/mémoire supplémentaire par rapport au moteur YUY2 stable.
            if (_antiAliasingMode != "Off")
            {
                CreateFilterTarget(out _aaTexture, out _aaRtv, out _aaSrv, true);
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
            if (FullPipelineDiagnostic)
            {
                using (var code = ShaderBytecode.Compile(Hlsl, "ComparePS", "ps_4_0").Bytecode)
                    _comparisonShader = new PixelShader(_device, code);
            }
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
            _paramsBuffer = CreateShaderConstantsBuffer();
            if (_superScaleMode > 0) _superParamsBuffer = CreateShaderConstantsBuffer();
            if (NeedsDiagnosticReference) _referenceParamsBuffer = CreateShaderConstantsBuffer();
            _paramsValid = _superParamsValid = _referenceParamsValid = false;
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

        private void CreateSuperTarget()
        {
            // Fixed source-relative size, independent of the window. Limit extra allocation
            // to UHD; sources already above UHD are not reconstructed to a smaller texture.
            double requested = _superScaleMode == 2 ? 4.0/3.0 : 2.0;
            double factor = Math.Max(1.0, Math.Min(requested, Math.Min(3840.0/_sourceWidth,2160.0/_sourceHeight)));
            _superWidth = Math.Max(1,(int)Math.Round(_sourceWidth*factor));
            _superHeight = Math.Max(1,(int)Math.Round(_sourceHeight*factor));
            _superTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _superWidth, Height = _superHeight, ArraySize = 1, MipLevels = 1,
                Format = DxgiFormat.R16G16B16A16_Float,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                Usage = D3DResourceUsage.Default, CpuAccessFlags = CpuAccessFlags.None,
                SampleDescription = new SampleDescription(1,0)
            });
            _superRtv = new RenderTargetView(_device,_superTexture);
            _superSrv = new ShaderResourceView(_device,_superTexture);
            using (var code = ShaderBytecode.Compile(Hlsl,"SuperReconstructPS","ps_4_0").Bytecode)
                _superReconstructShader = new PixelShader(_device,code);
            using (var code = ShaderBytecode.Compile(Hlsl,"SuperResolvePS","ps_4_0").Bytecode)
                _superResolveShader = new PixelShader(_device,code);
        }

        private void CreateAdaptiveSharpTarget()
        {
            _adaptiveTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _surfaceWidth, Height = _surfaceHeight,
                ArraySize = 1, MipLevels = 1, Format = DxgiFormat.R16G16B16A16_Float,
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

        private void CreateComparisonTarget()
        {
            _comparisonTexture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _surfaceWidth, Height = _surfaceHeight, ArraySize = 1, MipLevels = 1,
                Format = NeedsDiagnosticReference ? DxgiFormat.R16G16B16A16_Float : DxgiFormat.B8G8R8A8_UNorm,
                Usage = D3DResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.None, SampleDescription = new SampleDescription(1,0)
            });
            _comparisonRtv = new RenderTargetView(_device,_comparisonTexture);
            _comparisonSrv = new ShaderResourceView(_device,_comparisonTexture);
        }
        private void ReleaseComparisonTarget()
        {
            _comparisonSrv?.Dispose(); _comparisonSrv = null;
            _comparisonRtv?.Dispose(); _comparisonRtv = null;
            _comparisonTexture?.Dispose(); _comparisonTexture = null;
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

        private void CreateFilterTarget(out Texture2D texture, out RenderTargetView target, out ShaderResourceView view, bool color = false)
        {
            texture = new Texture2D(_device, new Texture2DDescription
            {
                Width = _sourceWidth, Height = _sourceHeight,
                ArraySize = 1, MipLevels = 1, Format = color ? DxgiFormat.R16G16B16A16_Float : DxgiFormat.B8G8R8A8_UNorm,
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
            ReleaseComparisonTarget();
            _device.ImmediateContext.ClearState();
            _swapChain.ResizeBuffers(2, w, h, DxgiFormat.B8G8R8A8_UNorm, SwapChainFlags.None);
            _surfaceWidth = w; _surfaceHeight = h;
            CreateRenderTarget();
            if (_useAdaptiveSharp) CreateAdaptiveSharpTarget();
            if (FullPipelineDiagnostic) CreateComparisonTarget();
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
            public Vector4 RestorationOptions;
            public Vector4 Presentation;
        }

        private D3DBuffer CreateShaderConstantsBuffer()
        {
            return new D3DBuffer(_device, new BufferDescription
            {
                SizeInBytes = 96, BindFlags = BindFlags.ConstantBuffer,
                Usage = D3DResourceUsage.Default, CpuAccessFlags = CpuAccessFlags.None
            });
        }

        private static bool SameVector(Vector4 a, Vector4 b)
        {
            // Exact comparisons, rather than a tolerance-based vector comparison.
            return a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.W == b.W;
        }

        private static void UpdateConstantsIfChanged(SharpDX.Direct3D11.DeviceContext context,
            D3DBuffer buffer, ref ShaderConstants values, ref ShaderConstants cached, ref bool valid)
        {
            if (valid && SameVector(values.Dimensions, cached.Dimensions) && SameVector(values.Settings, cached.Settings) &&
                SameVector(values.PostOptions, cached.PostOptions) && SameVector(values.ChromaCoordinates, cached.ChromaCoordinates) &&
                SameVector(values.RestorationOptions, cached.RestorationOptions) && SameVector(values.Presentation, cached.Presentation)) return;
            context.UpdateSubresource(ref values, buffer);
            cached = values;
            valid = true;
        }

        private int Draw()
        {
            if (_interpolateFrames && !_canGenerateFrames)
                InvalidateInterpolationHistory();
            var context = _device.ImmediateContext;
            CalculatePresentationViewport();
            // Negative or zero enabled sharpening means softness/neutrality;
            // never override that explicit user choice with adaptive sharpening.
            bool enlarged = _presentationWidth > _sourceWidth * 1.01 || _presentationHeight > _sourceHeight * 1.01;
            bool reduced = _presentationWidth < _sourceWidth * 0.99 || _presentationHeight < _sourceHeight * 0.99;
            float scalingMode = _reconstructionLevel > 0 ? 4f : !_highQualityUpscale ? 0f : reduced ? 3f : enlarged ? (_edgeDirectedUpscale ? 2f : 1f) : 0f;
            bool adaptiveSharp = _useAdaptiveSharp &&
                (!_profile.SharpenEnabled || _profile.SharpenAmount > 0) && (enlarged || reduced || string.Equals(_profile.UpscalingFilter, "AdaptiveSharp", StringComparison.OrdinalIgnoreCase));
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
                    scalingMode,
                    adaptiveSharp ? (_profile.SharpenEnabled && _profile.SharpenAmount > 0
                        ? Math.Min(0.35f, _profile.SharpenAmount / 250f) : 0.12f) : 0f),
                ChromaCoordinates = new Vector4(_chromaOffsetX, _chromaOffsetY,
                    ((_inputMode == 0 || _inputMode == 4) && !FullPipelineDiagnostic) ? _chromaDebugView : 0, _restorationAmount),
                RestorationOptions = new Vector4(_deblockAmount, _deringAmount, FullPipelineDiagnostic ? _chromaDebugView : 0, _reconstructionLevel),
                Presentation = new Vector4(_presentationX, _presentationY, _presentationWidth, _presentationHeight)
            };
            UpdateConstantsIfChanged(context, _paramsBuffer, ref options, ref _cachedParams, ref _paramsValid);
            context.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
            context.VertexShader.Set(_vertexShader);
            context.PixelShader.SetSampler(0, _sampler);
            context.PixelShader.SetConstantBuffer(0, _paramsBuffer);

            // Unscaled, zero-sharpen frames can be decoded directly into the
            // backbuffer: one GPU render pass instead of two (especially 4K).
            bool noSharpen = !adaptiveSharp && (!_gpuEnhancementsEnabled || !_profile.SharpenEnabled || _profile.SharpenAmount == 0);
            bool directConversion = _superScaleMode == 0 && !_canGenerateFrames && _chromaDebugView == 0 && _antiAliasingMode == "Off" && noSharpen && !UseRestoration && _reconstructionLevel == 0 &&
                                    _sourceWidth == _surfaceWidth && _sourceHeight == _surfaceHeight &&
                                    Math.Abs(_displayPixelAspect - 1.0) < 0.0001;
            if (directConversion)
            {
                if (_lastRenderPathKind != 0)
                {
                    _lastRenderPath = "conversion directe";
                    _lastRenderPathKind = 0;
                }
                context.OutputMerger.SetTargets(_rtv);
                context.Rasterizer.SetViewport(0, 0, _surfaceWidth, _surfaceHeight);
                context.PixelShader.Set(_convertShader);
                context.PixelShader.SetShaderResource(0, _uploadViews[_uploadIndex]);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(0, null);
                _swapChain.Present(_previewVsync ? 1 : 0, PresentFlags.None);
                return 1;
            }

            // Independent neutral reference, from the exact same uploaded frame.
            if (NeedsDiagnosticReference)
            {
                var neutral = options;
                neutral.PostOptions = Vector4.Zero;
                neutral.Settings.X = 0f;
                neutral.ChromaCoordinates.Z = 0f;
                neutral.ChromaCoordinates.W = 0f;
                neutral.RestorationOptions = Vector4.Zero;
                UpdateConstantsIfChanged(context, _referenceParamsBuffer, ref neutral, ref _cachedReferenceParams, ref _referenceParamsValid);
                context.PixelShader.SetConstantBuffer(0, _referenceParamsBuffer);
                context.OutputMerger.SetTargets(_gainReferenceRtv);
                context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
                context.PixelShader.Set(_convertShader);
                context.PixelShader.SetShaderResource(0, _uploadViews[_uploadIndex]);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(0, null);
                context.PixelShader.SetConstantBuffer(0, _paramsBuffer);
            }
            // Étape 1 : décodage YUY2/NV12/UYVY en RGB, une fois par pixel.
            context.OutputMerger.SetTargets(_convertedRtv);
            context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
            context.PixelShader.Set(_convertShader);
            context.PixelShader.SetShaderResource(0, _uploadViews[_uploadIndex]);
            context.Draw(3, 0);
            context.PixelShader.SetShaderResource(0, null);

            ShaderResourceView nativeRgb = _convertedSrv;
            if (UseRestoration)
            {
                context.OutputMerger.SetTargets(_restoreRtv);
                context.PixelShader.Set(_restoreShader);
                context.PixelShader.SetShaderResource(1, _convertedSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(1, null);
                nativeRgb = _restoreSrv;
            }
            // Passe AA facultative, avant le sharpen. Lorsque la netteté est
            // coupée et qu'il n'y a pas de redimensionnement, AA -> backbuffer.
            bool aaDirect = _superScaleMode == 0 && !FullPipelineDiagnostic && !_canGenerateFrames && _antiAliasingMode != "Off" && noSharpen && _debandAmount == 0f && _reconstructionLevel == 0 &&
                            _sourceWidth == _surfaceWidth && _sourceHeight == _surfaceHeight &&
                            Math.Abs(_displayPixelAspect - 1.0) < 0.0001;
            if (_antiAliasingMode == "FXAA")
            {
                context.OutputMerger.SetTargets(aaDirect ? _rtv : _aaRtv);
                context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
                context.PixelShader.Set(_fxaaShader);
                context.PixelShader.SetShaderResource(1, nativeRgb);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(1, null);
            }
            else if (_antiAliasingMode == "SMAA")
            {
                // Détection des bords à partir de la même image RGB que FXAA.
                context.OutputMerger.SetTargets(_edgeRtv);
                context.Rasterizer.SetViewport(0, 0, _sourceWidth, _sourceHeight);
                context.PixelShader.Set(_smaaEdgeShader);
                context.PixelShader.SetShaderResource(1, nativeRgb);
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
                context.PixelShader.SetShaderResource(1, nativeRgb);
                context.PixelShader.SetShaderResource(3, _weightSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(1, null);
                context.PixelShader.SetShaderResource(3, null);
            }
            if (aaDirect)
            {
                if (_lastRenderPathKind != 1)
                {
                    _lastRenderPath = "conversion + " + (UseRestoration ? "restauration + " : "") + _antiAliasingMode + " directe";
                    _lastRenderPathKind = 1;
                }
                _swapChain.Present(_previewVsync ? 1 : 0, PresentFlags.None);
                return 1;
            }

            // Dernière passe : échantillonnage/affichage, sharpen facultatif.
            // Si AA est activé, on traite la texture AA et non l'entrée brute.
            RenderTargetView finalTarget = FullPipelineDiagnostic ? _comparisonRtv : _rtv;
            if (FullPipelineDiagnostic && ((_presentationX <= 0.5f && _presentationY <= 0.5f) || adaptiveSharp))
                context.ClearRenderTargetView(finalTarget, new SharpDX.Mathematics.Interop.RawColor4(0,0,0,1));
            if (_superScaleMode > 0)
            {
                var superOptions = options;
                superOptions.PostOptions.Z = _superScaleMode;
                UpdateConstantsIfChanged(context, _superParamsBuffer, ref superOptions, ref _cachedSuperParams, ref _superParamsValid);
                context.PixelShader.SetConstantBuffer(0, _superParamsBuffer);
                context.OutputMerger.SetTargets(_superRtv);
                context.Rasterizer.SetViewport(0,0,_superWidth,_superHeight);
                context.PixelShader.Set(_superReconstructShader);
                context.PixelShader.SetShaderResource(1,_antiAliasingMode == "Off" ? nativeRgb : _aaSrv);
                context.Draw(3,0);
                context.PixelShader.SetShaderResource(1,null);
                context.PixelShader.SetConstantBuffer(0, _paramsBuffer);
                context.OutputMerger.SetTargets(finalTarget);
                SetPresentationViewport(context,finalTarget);
                context.PixelShader.Set(_superResolveShader);
                context.PixelShader.SetShaderResource(9,_superSrv);
                context.Draw(3,0);
                context.PixelShader.SetShaderResource(9,null);
            }
            else
            {
            context.OutputMerger.SetTargets(adaptiveSharp ? _adaptiveRtv : finalTarget);
            if (adaptiveSharp && _presentationX <= 0.5f && _presentationY <= 0.5f)
                context.ClearRenderTargetView(_adaptiveRtv,
                    new SharpDX.Mathematics.Interop.RawColor4(0, 0, 0, 1));
            SetPresentationViewport(context, adaptiveSharp ? _adaptiveRtv : finalTarget);
            context.PixelShader.Set(_pixelShader);
            context.PixelShader.SetShaderResource(1, _antiAliasingMode == "Off" ? nativeRgb : _aaSrv);
            context.Draw(3, 0);
            context.PixelShader.SetShaderResource(1, null);
            if (adaptiveSharp)
            {
                // Upscale is complete; now sample at final display resolution.
                // Unbind the intermediate RTV before using it as a texture.
                context.OutputMerger.SetTargets(finalTarget);
                context.Rasterizer.SetViewport(0, 0, _surfaceWidth, _surfaceHeight);
                context.PixelShader.Set(_adaptiveSharpShader);
                context.PixelShader.SetShaderResource(6, _adaptiveSrv);
                context.Draw(3, 0);
                context.PixelShader.SetShaderResource(6, null);
            }
            }
            if (FullPipelineDiagnostic)
            {
                context.OutputMerger.SetTargets(_rtv);
                SetPresentationViewport(context, _rtv);
                context.PixelShader.Set(_comparisonShader);
                context.PixelShader.SetShaderResource(0, _uploadViews[_uploadIndex]);
                context.PixelShader.SetShaderResource(7, _comparisonSrv);
                if (NeedsDiagnosticReference) context.PixelShader.SetShaderResource(8, _gainReferenceSrv);
                context.Draw(3,0);
                if (NeedsDiagnosticReference) context.PixelShader.SetShaderResource(8,null);
                context.PixelShader.SetShaderResource(0,null);
                context.PixelShader.SetShaderResource(7,null);
            }
            int pathKind = adaptiveSharp ? 3 : 2;
            if (_lastRenderPathKind != pathKind)
            {
                _lastRenderPath = "conversion" + (UseRestoration ? (_chromaMode == 5 ? " + Repair Y/chroma" : " + restauration") : "") + (_antiAliasingMode != "Off" ? " + " + _antiAliasingMode : "") + (_superScaleMode > 0 ? " + super " + _superWidth + "x" + _superHeight + " + resolve" : " + final") + (adaptiveSharp ? " + netteté adaptative" : "") + (AmplifyPostProcess ? " + amplification x" + PostProcessGain : FullPipelineDiagnostic ? " + diagnostic " + _chromaDebugView : "");
                _lastRenderPathKind = pathKind;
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
            ReleaseComparisonTarget();
            _superSrv?.Dispose(); _superSrv = null;
            _superRtv?.Dispose(); _superRtv = null;
            _superTexture?.Dispose(); _superTexture = null;
            _superReconstructShader?.Dispose(); _superReconstructShader = null;
            _superResolveShader?.Dispose(); _superResolveShader = null;
            _adaptiveSharpShader?.Dispose(); _adaptiveSharpShader = null;
            _comparisonShader?.Dispose(); _comparisonShader = null;
            _interpShader?.Dispose(); _interpShader = null;
            _interpCopyShader?.Dispose(); _interpCopyShader = null;
            _interpParamsBuffer?.Dispose(); _interpParamsBuffer = null;
            _restoreRtv?.Dispose(); _restoreRtv = null;
            _restoreSrv?.Dispose(); _restoreSrv = null;
            _restoreTexture?.Dispose(); _restoreTexture = null;
            _restoreShader?.Dispose(); _restoreShader = null;
            _gainReferenceSrv?.Dispose(); _gainReferenceSrv = null;
            _gainReferenceRtv?.Dispose(); _gainReferenceRtv = null;
            _gainReferenceTexture?.Dispose(); _gainReferenceTexture = null;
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
            _superParamsBuffer?.Dispose(); _superParamsBuffer = null;
            _referenceParamsBuffer?.Dispose(); _referenceParamsBuffer = null;
            _paramsValid = _superParamsValid = _referenceParamsValid = false;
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
