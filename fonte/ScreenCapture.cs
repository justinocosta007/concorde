// launcher 21: captura própria da tela/janela pra live, igual o Discord faz (sem a captura do navegador).
// O navegador captura pelo Windows com o ajuste padrão de "1 quadro a cada 1/60 s": num monitor de 144 Hz isso vira
// 1 quadro a cada 3 do monitor = 48 fps (medido em 21/12/2026). Aqui a captura pede "sem intervalo mínimo"
// (MinUpdateInterval = 0, Windows 11 24H2 em diante), solta 60 quadros por segundo certinhos, a placa de vídeo
// converte pro formato do vídeo (NV12) e cada quadro vai pro app por WebSocket (só a página do próprio Concorde).
// O app põe os quadros na live; o resto (codificar e mandar pros amigos) continua igual.
// launcher 24: com um jogo ocupando a placa, cada quadro esperava ~16 ms a placa devolver a imagem, e enquanto isso o Windows
// não entregava o próximo. Agora a captura manda a placa converter e já segue; outra linha pega cada quadro quando fica pronto
// (até 3 na placa ao mesmo tempo). Medido em 24/12/2026 com jogo pesado a 56 fps: de 41,6 pra 53,0 fps, com o jogo igual.
// (Pedir prioridade na placa pra captura, como outros programas fazem, foi medido junto e não ajudou: 53,1. Ficou de fora.)
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

static class ScreenCapture
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow(IntPtr window, ref Guid iid);
        IntPtr CreateForMonitor(IntPtr monitor, ref Guid iid);
    }
    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDirect3DDxgiInterfaceAccess { IntPtr GetInterface(ref Guid iid); }

    [StructLayout(LayoutKind.Sequential)] struct TexDesc { public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CPUAccessFlags, MiscFlags; }
    [StructLayout(LayoutKind.Sequential)] struct BufDesc { public uint ByteWidth, Usage, BindFlags, CPUAccessFlags, MiscFlags, StructureByteStride; }
    [StructLayout(LayoutKind.Sequential)] struct UavDesc { public uint Format, ViewDimension, FirstElement, NumElements, Flags; }
    [StructLayout(LayoutKind.Sequential)] struct SampDesc { public uint Filter, AddressU, AddressV, AddressW; public float MipLODBias; public uint MaxAnisotropy, ComparisonFunc; public float B0, B1, B2, B3, MinLOD, MaxLOD; }
    [StructLayout(LayoutKind.Sequential)] struct Mapped { public IntPtr pData; public uint RowPitch, DepthPitch; }

    // métodos COM do Direct3D 11, chamados pela posição na tabela de métodos (sem declarar as interfaces inteiras)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DCreateTexture2D(IntPtr self, ref TexDesc d, IntPtr init, out IntPtr tex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DCreateBuffer(IntPtr self, ref BufDesc d, IntPtr init, out IntPtr buf);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DCreateSRV(IntPtr self, IntPtr res, IntPtr desc, out IntPtr srv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DCreateUAV(IntPtr self, IntPtr res, ref UavDesc d, out IntPtr uav);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DCreateCS(IntPtr self, IntPtr code, IntPtr len, IntPtr linkage, out IntPtr cs);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DCreateSampler(IntPtr self, ref SampDesc d, out IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DCSSetShader(IntPtr self, IntPtr cs, IntPtr inst, uint n);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DCSSetPtrs(IntPtr self, uint start, uint n, IntPtr[] arr);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DCSSetUAVs(IntPtr self, uint start, uint n, IntPtr[] uavs, IntPtr counts);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DDispatch(IntPtr self, uint x, uint y, uint z);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DCopyResource(IntPtr self, IntPtr dst, IntPtr src);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DMap(IntPtr self, IntPtr res, uint sub, uint type, uint flags, out Mapped m);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DUnmap(IntPtr self, IntPtr res, uint sub);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DVoid(IntPtr self); // launcher 24: ClearState e Flush
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DRemovido(IntPtr self); // launcher 24: GetDeviceRemovedReason
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate void DGetDesc(IntPtr self, out TexDesc d);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate IntPtr DBlobPtr(IntPtr self);

    [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr levels, uint nLevels, uint sdk, out IntPtr device, out int level, out IntPtr context);
    [DllImport("d3d11.dll")] static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)] static extern int D3DCompile(string src, IntPtr size, string name, IntPtr defines,
        IntPtr include, string entry, string target, uint f1, uint f2, out IntPtr code, out IntPtr errors);

    delegate bool EnumProc(IntPtr h, IntPtr p);
    delegate bool MonitorProc(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, IntPtr p);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorProc f, IntPtr data);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX { public int cbSize; public int L, T, R, B, WL, WT, WR, WB; public uint dwFlags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFOEX mi);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra; public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels; public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string dev, int mode, ref DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);

    static T Vt<T>(IntPtr obj, int i) where T : class
    {
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), i * IntPtr.Size), typeof(T));
    }
    static void Ok(int hr, string what) { if (hr < 0) throw new Exception(what + " falhou: 0x" + hr.ToString("X8")); }
    static void Rel(ref IntPtr p) { if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; } }
    // launcher 24: devolve um objeto do Windows na hora (sem isso ele fica até a limpeza do .NET, que quase nunca roda aqui)
    static void Solta(object o) { try { if (o != null && Marshal.IsComObject(o)) Marshal.FinalReleaseComObject(o); } catch { } }
    static Guid IID_DXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    static Guid IID_Tex2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    static Guid IID_Item = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    // só vale a pena com o Windows que deixa tirar o intervalo mínimo (sem ele a captura fica nos mesmos 48 fps do navegador)
    static int supported = -1;
    public static bool Supported
    {
        get
        {
            if (supported < 0)
            {
                try
                {
                    supported = GraphicsCaptureSession.IsSupported() &&
                        Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval") ? 1 : 0;
                }
                catch { supported = 0; }
            }
            return supported == 1;
        }
    }

    static string Esc(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char ch in s ?? "")
        {
            if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
            else if (ch < 32) sb.Append("\\u").Append(((int)ch).ToString("x4"));
            else sb.Append(ch);
        }
        return sb.Append('"').ToString();
    }

    class Mon { public IntPtr H; public string Dev; public int W, Hh, Hz; public bool Primary; }
    static List<Mon> Monitors()
    {
        var list = new List<Mon>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, dc, r, d) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(MONITORINFOEX)) };
            if (GetMonitorInfo(h, ref mi))
            {
                var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf(typeof(DEVMODE)) };
                int hz = EnumDisplaySettings(mi.szDevice, -1, ref dm) ? dm.dmDisplayFrequency : 0;
                list.Add(new Mon { H = h, Dev = mi.szDevice, W = mi.R - mi.L, Hh = mi.B - mi.T, Hz = hz, Primary = (mi.dwFlags & 1) != 0 });
            }
            return true;
        }, IntPtr.Zero);
        list.Sort((a, b) => b.Primary.CompareTo(a.Primary));
        return list;
    }

    // o que dá pra transmitir: telas e janelas (sem a do próprio Concorde e sem janelas escondidas do Windows)
    public static string SourcesJson(int selfPid, string dataDir)
    {
        var sb = new StringBuilder("{\"supported\":" + (Supported ? "true" : "false") + ",\"screens\":[");
        int i = 0;
        foreach (var m in Monitors())
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":\"m:" + i + "\",\"w\":" + m.W + ",\"h\":" + m.Hh + ",\"hz\":" + m.Hz + ",\"primary\":" + (m.Primary ? "true" : "false") + "}");
            i++;
        }
        sb.Append("],\"windows\":[");
        var skip = AppAudio.ConcordeBrowserPids(dataDir);
        skip.Add(selfPid);
        var names = new Dictionary<uint, string>();
        bool first = true;
        EnumWindows((h, p) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;        // escondida ou janela "filha" (caixinhas)
            if ((GetWindowLong(h, -20) & 0x80) != 0) return true;                          // WS_EX_TOOLWINDOW: barras e menus
            int cloaked; if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true; // de outra área de trabalho / app suspenso
            int len = GetWindowTextLength(h); if (len == 0) return true;
            var t = new StringBuilder(len + 1); GetWindowText(h, t, t.Capacity);
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (skip.Contains((int)pid)) return true;
            string name;
            if (!names.TryGetValue(pid, out name))
            {
                try { name = Process.GetProcessById((int)pid).ProcessName; } catch { name = ""; }
                names[pid] = name;
            }
            string title = t.ToString();
            if (name == "" || title == "Program Manager" || name == "TextInputHost" || name == "ShellExperienceHost" || name == "SearchHost") return true;
            if (!first) sb.Append(',');
            first = false;
            sb.Append("{\"id\":\"w:" + h.ToInt64().ToString(CultureInfo.InvariantCulture) + "\",\"title\":" + Esc(title) + ",\"app\":" + Esc(name) +
                ",\"min\":" + (IsIconic(h) ? "true" : "false") + "}");
            return true;
        }, IntPtr.Zero);
        return sb.Append("]}").ToString();
    }

    // HLSL: cada linha de execução faz um bloco de 4x2 pixels -> 2 palavras de Y e 1 de UV (NV12, BT.709, faixa limitada).
    // SX/SY = pedaço da textura que tem imagem (quando a janela diminui, a textura da captura continua maior).
    const string HLSL = @"
Texture2D<float4> src : register(t0);
SamplerState smp : register(s0);
RWByteAddressBuffer dst : register(u0);
#define W __W__
#define H __H__
#define SX __SX__
#define SY __SY__
static const float3 K = float3(0.2126, 0.7152, 0.0722);
float3 px(float x, float y) { return src.SampleLevel(smp, float2((x + 0.5) / W * SX, (y + 0.5) / H * SY), 0).rgb; }
uint b8(float v) { return (uint)round(clamp(v, 0.0, 255.0)); }
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID) {
  uint bx = id.x * 4, by = id.y * 2;
  if (bx >= W || by >= H) return;
  float3 c[8];
  [unroll] for (int i = 0; i < 4; i++) { c[i] = px(bx + i, by); c[4 + i] = px(bx + i, by + 1); }
  uint y0 = 0, y1 = 0, uv = 0;
  [unroll] for (int j = 0; j < 4; j++) {
    y0 |= b8(16.0 + 219.0 * dot(c[j], K)) << (8 * j);
    y1 |= b8(16.0 + 219.0 * dot(c[4 + j], K)) << (8 * j);
  }
  [unroll] for (int k = 0; k < 2; k++) {
    float3 m = (c[2 * k] + c[2 * k + 1] + c[4 + 2 * k] + c[5 + 2 * k]) * 0.25;
    float e = dot(m, K);
    uv |= (b8(128.0 + 224.0 * (m.b - e) / 1.8556) << (16 * k)) | (b8(128.0 + 224.0 * (m.r - e) / 1.5748) << (16 * k + 8));
  }
  dst.Store(by * W + bx, y0);
  dst.Store((by + 1) * W + bx, y1);
  dst.Store(W * H + (by / 2) * W + bx, uv);
}";

    // launcher 24: relógio fino do Windows durante a live (a linha de leitura confere a placa de 1 em 1 ms)
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);

    static readonly object current = new object();
    static Session live; // uma captura por vez (o app só transmite uma tela)

    // o app abriu ws://.../api/capture?src=...&w=&h=&fps= : captura até a conexão fechar
    public static void Serve(HttpListenerContext c)
    {
        WebSocket ws;
        try { ws = c.AcceptWebSocketAsync(null).Result.WebSocket; } catch { return; }
        Serve(ws, c.Request.QueryString);
    }
    // launcher 24: a mesma captura, venha a conexão pelo servidor do Windows (v53 e anteriores) ou pela direta
    public static void Serve(WebSocket ws, NameValueCollection q)
    {
        int w, h, fps;
        int.TryParse(q["w"], out w); int.TryParse(q["h"], out h); int.TryParse(q["fps"], out fps);
        var s = new Session(ws, q["src"] ?? "", Clamp(w, 160, 3840, 1920), Clamp(h, 90, 2160, 1080), Clamp(fps, 5, 60, 60));
        Session old;
        lock (current) { old = live; live = s; }
        if (old != null) old.Stop();
        Aviso.Muda(1); // launcher 29
        try { s.Run(); }
        catch (Exception e) { Program.Log("captura: " + e.Message); s.Send("erro:" + e.Message); }
        finally
        {
            Aviso.Muda(-1); s.Stop();
            bool livre; lock (current) { if (live == s) live = null; livre = live == null; }
            // launcher 24: acabou a live: o .NET devolve agora o que sobrou (ele quase nunca limpa sozinho num programa parado)
            if (livre) try { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); } catch { }
        }
    }
    static int Clamp(int v, int lo, int hi, int def) { return v <= 0 ? def : Math.Max(lo, Math.Min(hi, v)); }

    class Session
    {
        readonly WebSocket ws; readonly string src;
        volatile int maxW, maxH, fps;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly object gpu = new object();
        IntPtr dev, ctx, cs, samp, uavBuf, uav, copyTex, srv;
        // launcher 24: até 3 quadros na placa ao mesmo tempo, cada um na sua área de leitura; saem na ordem em que entraram.
        // Tudo isto é protegido por "gpu".
        const int NSLOT = 3;
        readonly IntPtr[] stg = new IntPtr[NSLOT];
        readonly bool[] slotBusy = new bool[NSLOT];
        readonly double[] slotT = new double[NSLOT]; readonly long[] slotTick = new long[NSLOT];
        readonly Queue<int> slotOrder = new Queue<int>();
        readonly AutoResetEvent rbEv = new AutoResetEvent(false);
        double waitSum, waitMax; long nRead, nGpuBusy; bool fineClock;
        uint W, H, texW, texH, cW, cH; double sx = 1, sy = 1;
        int lastCW, lastCH;
        IDirect3DDevice device;
        GraphicsCaptureItem item;
        Direct3D11CaptureFramePool pool;
        GraphicsCaptureSession session;
        volatile bool resize;
        // launcher 24 (vazamento): os avisos do Windows ficam guardados pra poderem ser DESLIGADOS no fim. Fechar a captura não desliga
        // os avisos: cada um segurava a sessão inteira, e com ela o dispositivo da placa, os quadros e ~20 threads. Medido em
        // 24/12/2026: 44 MB, 584 recursos, 20 threads e ~32 MB de memória da placa por live, até fechar o programa.
        Windows.Foundation.TypedEventHandler<Direct3D11CaptureFramePool, object> onFrame;
        Windows.Foundation.TypedEventHandler<GraphicsCaptureItem, object> onClosed;
        volatile bool ending; int inFrame; long nArr, nEarly;
        // v50 (launcher 22): os quadros vão por uma fila curta, numa linha própria de envio. Antes o quadro novo era jogado
        // fora sempre que o anterior ainda estava passando pra página; em Quad HD (5,5 MB por quadro) isso dava ~55 fps.
        // Até 3 quadros na memória: um indo, um esperando (sempre o mais novo) e um sendo preparado.
        readonly object qk = new object();
        readonly List<byte[]> freeBufs = new List<byte[]>();
        readonly AutoResetEvent qEv = new AutoResetEvent(false);
        byte[] pending; int bufCount; int bufBytes; long nSkip;
        // v50: tempos (vão pro registro no fim): envio e preparo do quadro, em ms
        double sendSum, sendMax, convSum, convMax; long nSent, nSlowSend;
        // o WebSocket só manda uma coisa por vez: quadro e aviso de texto passam por esta "porta"
        readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        double due; long nFrame;
        DCSSetShader cssetShader; DCSSetPtrs csSetSrv, csSetSamp; DCSSetUAVs csSetUav; DDispatch dispatch;
        DCopyResource copy; DMap map; DUnmap unmap;

        public Session(WebSocket ws, string src, int w, int h, int fps) { this.ws = ws; this.src = src; maxW = w; maxH = h; this.fps = fps; }

        public void Send(string text)
        {
            if (!gate.Wait(2000)) return;
            try { ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, CancellationToken.None).Wait(2000); }
            catch { }
            finally { gate.Release(); }
        }
        public void Stop() { stop.Set(); }
        // launcher 24: a placa de vídeo reiniciou (o jogo travou a placa, o driver foi atualizado)? O Windows para de entregar quadros
        // sem avisar ninguém, e a live ficava congelada na última imagem.
        const string CAIU = "a placa de vídeo reiniciou, comece a live de novo";
        bool PlacaCaiu() { lock (gpu) try { return dev != IntPtr.Zero && Vt<DRemovido>(dev, 39)(dev) < 0; } catch { return false; } }

        public void Run()
        {
            int lvl;
            Ok(D3D11CreateDevice(IntPtr.Zero, 1, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out dev, out lvl, out ctx), "D3D11CreateDevice");
            try
            {
                cssetShader = Vt<DCSSetShader>(ctx, 69); csSetSrv = Vt<DCSSetPtrs>(ctx, 67); csSetUav = Vt<DCSSetUAVs>(ctx, 68);
                csSetSamp = Vt<DCSSetPtrs>(ctx, 70); dispatch = Vt<DDispatch>(ctx, 41); copy = Vt<DCopyResource>(ctx, 47);
                map = Vt<DMap>(ctx, 14); unmap = Vt<DUnmap>(ctx, 15);
                var sd = new SampDesc { Filter = 0x15, AddressU = 3, AddressV = 3, AddressW = 3, MaxAnisotropy = 1, ComparisonFunc = 1, MaxLOD = float.MaxValue };
                Ok(Vt<DCreateSampler>(dev, 23)(dev, ref sd, out samp), "CreateSamplerState");
                IntPtr dxgi = IntPtr.Zero, insp = IntPtr.Zero;
                try
                {
                    Ok(Marshal.QueryInterface(dev, ref IID_DXGIDevice, out dxgi), "IDXGIDevice");
                    Ok(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out insp), "CreateDirect3D11DeviceFromDXGIDevice");
                    device = (IDirect3DDevice)Marshal.GetObjectForIUnknown(insp);
                }
                finally { Rel(ref dxgi); Rel(ref insp); }

                item = CreateItem(src);
                if (item == null) { Send("erro:essa tela ou janela não existe mais"); return; }
                onClosed = (s, e) => { if (!ending) Send("erro:a janela fechou"); stop.Set(); };
                item.Closed += onClosed;
                pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
                onFrame = (s, e) =>
                {
                    Interlocked.Increment(ref inFrame);
                    try { if (!ending) OnFrame(s); }
                    catch (Exception ex) { if (!ending) { Program.Log("captura (quadro): " + ex.Message); Send("erro:" + (PlacaCaiu() ? CAIU : ex.Message)); } stop.Set(); }
                    finally { Interlocked.Decrement(ref inFrame); }
                };
                pool.FrameArrived += onFrame;
                session = pool.CreateCaptureSession(item);
                SetProp(session, "IsCursorCaptureEnabled", true);   // igual a captura do navegador: com o cursor
                try { AskBorderless(); } catch { } // Windows sem essa permissão: segue (com a moldura)
                SetProp(session, "IsBorderRequired", false);       // sem a moldura amarela em volta
                if (!SetProp(session, "MinUpdateInterval", TimeSpan.Zero)) Program.Log("captura: MinUpdateInterval indisponível");
                lock (gpu) Size(item.Size.Width, item.Size.Height);
                Send("ok:{\"w\":" + W + ",\"h\":" + H + ",\"kind\":\"" + (src.StartsWith("m:") ? "monitor" : "window") + "\"}");
                var sender = new Thread(SendLoop); sender.IsBackground = true; sender.Start(); // v50
                try { timeBeginPeriod(1); fineClock = true; } catch { }
                var reader = new Thread(ReadLoop); reader.IsBackground = true; reader.Start(); // launcher 24
                session.StartCapture();
                Program.Log("captura própria: " + src + " -> " + W + "x" + H + " a " + fps + " fps");

                // mensagens do app: {"w":..,"h":..,"fps":..} quando a qualidade muda; fechar = parar
                var rx = new byte[512];
                var t = new Thread(() =>
                {
                    try
                    {
                        while (ws.State == WebSocketState.Open && !stop.WaitOne(0))
                        {
                            var r = ws.ReceiveAsync(new ArraySegment<byte>(rx), CancellationToken.None).Result;
                            if (r.MessageType == WebSocketMessageType.Close) break;
                            if (r.MessageType != WebSocketMessageType.Text) continue;
                            string m = Encoding.UTF8.GetString(rx, 0, r.Count);
                            int nw = Num(m, "w"), nh = Num(m, "h"), nf = Num(m, "fps");
                            if (nw > 0) maxW = Clamp(nw, 160, 3840, 1920);
                            if (nh > 0) maxH = Clamp(nh, 90, 2160, 1080);
                            if (nf > 0) fps = Clamp(nf, 5, 60, 60);
                            resize = true;
                        }
                    }
                    catch { }
                    stop.Set();
                });
                t.IsBackground = true; t.Start();
                // o aviso de "janela fechou" do Windows nem sempre chega (ex.: o programa do jogo fecha de uma vez):
                // confere a cada segundo se a janela ainda existe
                long hv = 0; bool isWin = src.StartsWith("w:") && long.TryParse(src.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out hv);
                while (!stop.WaitOne(1000))
                {
                    if (isWin && !IsWindow(new IntPtr(hv))) { Send("erro:a janela fechou"); break; }
                    if (PlacaCaiu()) { Program.Log("captura: " + CAIU); Send("erro:" + CAIU); break; } // launcher 24
                }
            }
            finally
            {
                // launcher 24: a ordem importa: desliga os avisos, espera o último quadro sair, fecha e só então solta tudo
                ending = true; stop.Set(); rbEv.Set();
                if (fineClock) { fineClock = false; try { timeEndPeriod(1); } catch { } }
                try { if (pool != null && onFrame != null) pool.FrameArrived -= onFrame; } catch { }
                try { if (item != null && onClosed != null) item.Closed -= onClosed; } catch { }
                for (int i = 0; i < 100 && Thread.VolatileRead(ref inFrame) > 0; i++) Thread.Sleep(10);
                try { if (session != null) session.Dispose(); } catch { }
                try { if (pool != null) pool.Dispose(); } catch { }
                lock (gpu)
                {
                    // o que ainda está ligado na placa segura o dispositivo vivo: desliga tudo e manda a placa terminar
                    if (ctx != IntPtr.Zero) try { Vt<DVoid>(ctx, 110)(ctx); Vt<DVoid>(ctx, 111)(ctx); } catch { } // ClearState, Flush
                    Rel(ref srv); Rel(ref copyTex); for (int i = 0; i < NSLOT; i++) Rel(ref stg[i]); slotOrder.Clear(); Rel(ref uav); Rel(ref uavBuf); Rel(ref cs); Rel(ref samp);
                    Rel(ref ctx); Rel(ref dev);
                }
                Solta(session); Solta(pool); Solta(item); Solta(device);
                session = null; pool = null; item = null; device = null; onFrame = null; onClosed = null;
                lock (qk) { freeBufs.Clear(); pending = null; }
                try { if (ws.State == WebSocketState.Open) ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(1000); } catch { }
                try { ws.Abort(); } catch { } // launcher 24: solta as linhas de envio e de recepção que ainda estiverem esperando (se já fechou, não faz nada)
                Program.Log("captura própria: fim (" + nFrame + " quadros, " + nSkip + " pulados; envio " + (nSent > 0 ? sendSum / nSent : 0).ToString("0.0", CultureInfo.InvariantCulture) + " ms (máx " + sendMax.ToString("0", CultureInfo.InvariantCulture) + ", " + nSlowSend + " lentos); preparo " + (nFrame > 0 ? convSum / nFrame : 0).ToString("0.0", CultureInfo.InvariantCulture) + " ms (máx " + convMax.ToString("0", CultureInfo.InvariantCulture) + "); o Windows entregou " + nArr + ", " + nEarly + " fora do ritmo; espera da placa " + (nRead > 0 ? waitSum / nRead : 0).ToString("0.0", CultureInfo.InvariantCulture) + " ms (máx " + waitMax.ToString("0", CultureInfo.InvariantCulture) + ", " + nGpuBusy + " sem vaga))");
            }
        }

        // Windows 11: pede pra capturar sem a moldura amarela (em método separado: no Windows antigo a classe nem existe)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void AskBorderless()
        {
            var op = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
            for (int i = 0; i < 40 && op.Status == Windows.Foundation.AsyncStatus.Started; i++) Thread.Sleep(50); // espera até 2 s
        }

        static int Num(string json, string key)
        {
            var m = System.Text.RegularExpressions.Regex.Match(json, "\"" + key + "\"\\s*:\\s*(\\d+)");
            int v; return m.Success && int.TryParse(m.Groups[1].Value, out v) ? v : 0;
        }

        // propriedades novas do Windows: só existem nas versões mais novas, por isso pelo nome (sem quebrar no Windows antigo)
        static bool SetProp(object o, string name, object v)
        {
            try
            {
                var p = o.GetType().GetProperty(name);
                if (p == null || !p.CanWrite) return false;
                p.SetValue(o, v, null); return true;
            }
            catch { return false; }
        }

        static GraphicsCaptureItem CreateItem(string src)
        {
            var fac = (IGraphicsCaptureItemInterop)WindowsRuntimeMarshal.GetActivationFactory(typeof(GraphicsCaptureItem));
            IntPtr p;
            if (src.StartsWith("w:"))
            {
                long hv; if (!long.TryParse(src.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out hv)) return null;
                var h = new IntPtr(hv); if (!IsWindow(h)) return null;
                p = fac.CreateForWindow(h, ref IID_Item);
            }
            else if (src.StartsWith("m:"))
            {
                int i; var mons = Monitors();
                if (!int.TryParse(src.Substring(2), out i) || i < 0 || i >= mons.Count) return null;
                p = fac.CreateForMonitor(mons[i].H, ref IID_Item);
            }
            else return null;
            try { return (GraphicsCaptureItem)Marshal.GetObjectForIUnknown(p); } finally { Marshal.Release(p); }
        }

        // tamanho que sai: cabe dentro do que a qualidade pede, sem esticar nem deformar (igual o navegador)
        void Size(int srcW, int srcH)
        {
            lastCW = srcW; lastCH = srcH;
            double k = Math.Min(1.0, Math.Min((double)maxW / Math.Max(1, srcW), (double)maxH / Math.Max(1, srcH)));
            uint w = (uint)Math.Max(64, Math.Round(srcW * k)), h = (uint)Math.Max(36, Math.Round(srcH * k));
            w -= w % 4; h -= h % 2;
            if (w == W && h == H && cs != IntPtr.Zero) return;
            W = w; H = h; Rel(ref cs); // o shader é refeito no próximo quadro (com o pedaço certo da textura)
            Rel(ref uav); Rel(ref uavBuf);
            for (int i = 0; i < NSLOT; i++) { Rel(ref stg[i]); slotBusy[i] = false; } slotOrder.Clear(); // os que estavam na placa no tamanho velho ficam de fora
            uint bytes = W * H * 3 / 2;
            var bd = new BufDesc { ByteWidth = bytes, Usage = 0, BindFlags = 0x80, MiscFlags = 0x20 };
            Ok(Vt<DCreateBuffer>(dev, 3)(dev, ref bd, IntPtr.Zero, out uavBuf), "CreateBuffer");
            var ud = new UavDesc { Format = 39, ViewDimension = 1, FirstElement = 0, NumElements = bytes / 4, Flags = 1 };
            Ok(Vt<DCreateUAV>(dev, 8)(dev, uavBuf, ref ud, out uav), "CreateUnorderedAccessView");
            var sdesc = new BufDesc { ByteWidth = bytes, Usage = 3, CPUAccessFlags = 0x20000 };
            for (int i = 0; i < NSLOT; i++) Ok(Vt<DCreateBuffer>(dev, 3)(dev, ref sdesc, IntPtr.Zero, out stg[i]), "CreateBuffer (leitura)");
            lock (qk) { freeBufs.Clear(); bufCount = 0; bufBytes = 32 + (int)bytes; } // v50: memória no tamanho novo
        }

        void Shader()
        {
            Rel(ref cs);
            string s = HLSL.Replace("__W__", W.ToString(CultureInfo.InvariantCulture)).Replace("__H__", H.ToString(CultureInfo.InvariantCulture))
                .Replace("__SX__", sx.ToString("0.000000", CultureInfo.InvariantCulture)).Replace("__SY__", sy.ToString("0.000000", CultureInfo.InvariantCulture));
            IntPtr code, err;
            int hr = D3DCompile(s, (IntPtr)s.Length, "nv12", IntPtr.Zero, IntPtr.Zero, "main", "cs_5_0", 1 << 15, 0, out code, out err);
            try
            {
                if (hr < 0) throw new Exception("shader: " + (err != IntPtr.Zero ? Marshal.PtrToStringAnsi(Vt<DBlobPtr>(err, 3)(err)) : hr.ToString("X8")));
                Ok(Vt<DCreateCS>(dev, 18)(dev, Vt<DBlobPtr>(code, 3)(code), Vt<DBlobPtr>(code, 4)(code), IntPtr.Zero, out cs), "CreateComputeShader");
            }
            finally { Rel(ref code); Rel(ref err); }
        }

        void OnFrame(Direct3D11CaptureFramePool s)
        {
            var f = s.TryGetNextFrame(); if (f == null) return;
            try { OneFrame(s, f); }
            finally { try { f.Dispose(); } catch { } Solta(f); } // launcher 24: devolve o quadro na hora
        }
        void OneFrame(Direct3D11CaptureFramePool s, Direct3D11CaptureFrame f)
        {
            {
                if (stop.WaitOne(0)) return;
                nArr++;
                var cz = f.ContentSize;
                // a janela mudou de tamanho: refaz a fila de quadros no tamanho novo
                if (cz.Width != lastCW || cz.Height != lastCH || resize)
                {
                    bool sizeChanged = cz.Width != lastCW || cz.Height != lastCH;
                    resize = false;
                    bool avisa;
                    lock (gpu)
                    {
                        if (dev == IntPtr.Zero) return; // launcher 23 (C23): a captura já parou (corrida entre redimensionar e parar)
                        uint ow = W, oh = H;
                        Size(Math.Max(1, cz.Width), Math.Max(1, cz.Height));
                        avisa = W != ow || H != oh;
                    }
                    if (avisa) Send("size:{\"w\":" + W + ",\"h\":" + H + "}"); // launcher 24: fora da trava (com a página parada, o aviso segurava a leitura e o fim da live)
                    if (sizeChanged) { s.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, cz); return; }
                }
                // ritmo: 1 quadro a cada 1/fps (com folga de 3 ms); os outros quadros da tela ficam de fora
                double t = f.SystemRelativeTime.TotalMilliseconds, period = 1000.0 / fps;
                if (due == 0) due = t;
                if (t < due - 3.0) { nEarly++; return; }
                // launcher 24: quem atrasou pode adiantar 1 quadro depois (jogo irregular a 50-58 fps perdia ~1 fps à toa; nunca passa do pedido)
                due = Math.Max(due, t - period) + period;
                if (ws.State != WebSocketState.Open) return;
                // launcher 24: manda a placa converter e já devolve este quadro ao Windows (quem espera a placa é a ReadLoop)
                lock (gpu)
                try
                {
                    if (dev == IntPtr.Zero) return;
                    int slot = -1;
                    for (int i = 0; i < NSLOT; i++) if (!slotBusy[i] && stg[i] != IntPtr.Zero) { slot = i; break; }
                    if (slot < 0) { nSkip++; nGpuBusy++; return; } // a placa ainda não devolveu os 3 anteriores: este fica de fora (não acumula atraso)
                    object sf = f.Surface;
                    IntPtr tex = IntPtr.Zero;
                    var cw = Stopwatch.StartNew();
                    try { tex = ((IDirect3DDxgiInterfaceAccess)sf).GetInterface(ref IID_Tex2D); Convert(tex, cz.Width, cz.Height, stg[slot]); }
                    finally { if (tex != IntPtr.Zero) Marshal.Release(tex); Solta(sf); } // a imagem do quadro também volta na hora
                    double cms = cw.Elapsed.TotalMilliseconds; convSum += cms; if (cms > convMax) convMax = cms;
                    slotBusy[slot] = true; slotT[slot] = t; slotTick[slot] = Stopwatch.GetTimestamp(); slotOrder.Enqueue(slot);
                }
                catch { stop.Set(); throw; }
                rbEv.Set();
            }
        }

        // launcher 24: linha de leitura. Pergunta à placa, sem esperar, se o quadro mais antigo ficou pronto; se ficou, copia pra
        // memória e põe na fila de envio.
        void ReadLoop()
        {
            try
            {
                while (!stop.WaitOne(0))
                {
                    int slot = -1; bool ready = false; byte[] buf = null; long tick = 0;
                    lock (gpu)
                    {
                        if (dev == IntPtr.Zero) break;
                        if (slotOrder.Count > 0)
                        {
                            slot = slotOrder.Peek();
                            Mapped m; int hr = map(ctx, stg[slot], 0, 1, 0x100000, out m); // D3D11_MAP_FLAG_DO_NOT_WAIT
                            if (hr != unchecked((int)0x887A000A)) // DXGI_ERROR_WAS_STILL_DRAWING: a placa ainda está nele
                            {
                                Ok(hr, "Map");
                                slotOrder.Dequeue(); ready = true; tick = slotTick[slot];
                                try
                                {
                                    uint bytes = W * H * 3 / 2;
                                    if (ws.State == WebSocketState.Open) buf = TakeBuf();
                                    if (buf != null && buf.Length == 32 + bytes)
                                    {
                                        Marshal.Copy(m.pData, buf, 32, (int)bytes);
                                        nFrame++;
                                        BitConverter.GetBytes(W).CopyTo(buf, 0); BitConverter.GetBytes(H).CopyTo(buf, 4);
                                        BitConverter.GetBytes((double)nFrame).CopyTo(buf, 8);
                                        BitConverter.GetBytes((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds).CopyTo(buf, 16);
                                        BitConverter.GetBytes(slotT[slot]).CopyTo(buf, 24);
                                    }
                                    else if (buf != null) { GiveBack(buf); buf = null; }
                                }
                                finally { unmap(ctx, stg[slot], 0); slotBusy[slot] = false; }
                            }
                        }
                    }
                    if (slot < 0) { rbEv.WaitOne(250); continue; } // nada na placa: espera o próximo quadro
                    if (!ready) { Thread.Sleep(1); continue; }     // ainda não ficou pronto: confere de novo em 1 ms
                    double wms = (Stopwatch.GetTimestamp() - tick) * 1000.0 / Stopwatch.Frequency;
                    waitSum += wms; nRead++; if (wms > waitMax) waitMax = wms;
                    if (buf == null) { nSkip++; continue; } // v50: um indo e um esperando pra página: este fica de fora
                    Enqueue(buf);
                }
            }
            catch (Exception e) { if (!ending) { Program.Log("captura (leitura): " + e.Message); Send("erro:" + (PlacaCaiu() ? CAIU : e.Message)); } stop.Set(); }
        }

        // v50: fila de envio (ver os campos lá em cima)
        byte[] TakeBuf()
        {
            lock (qk)
            {
                if (freeBufs.Count > 0) { var b = freeBufs[freeBufs.Count - 1]; freeBufs.RemoveAt(freeBufs.Count - 1); return b; }
                if (bufCount < 3 && bufBytes > 0) { bufCount++; return new byte[bufBytes]; }
                return null;
            }
        }
        void GiveBack(byte[] b)
        {
            lock (qk) if (b.Length == bufBytes) freeBufs.Add(b); // de outro tamanho (a qualidade mudou): só larga
        }
        void Enqueue(byte[] b)
        {
            lock (qk)
            {
                if (pending != null) { nSkip++; if (pending.Length == bufBytes) freeBufs.Add(pending); } // o que esperava fica velho: vai o novo
                pending = b;
            }
            qEv.Set();
        }
        void SendLoop()
        {
            try
            {
                while (!stop.WaitOne(0))
                {
                    if (!qEv.WaitOne(250)) continue;
                    byte[] b; lock (qk) { b = pending; pending = null; }
                    if (b == null) continue;
                    try
                    {
                        if (!gate.Wait(2000)) continue;
                        var sw = Stopwatch.StartNew();
                        // launcher 24: 30 s sem conseguir mandar = o app congelou de vez: encerra (antes esta linha esperava pra sempre)
                        try { if (!ws.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Binary, true, CancellationToken.None).Wait(30000)) { Program.Log("captura: 30 s sem conseguir mandar o quadro"); stop.Set(); } }
                        finally { gate.Release(); }
                        double ms = sw.Elapsed.TotalMilliseconds; sendSum += ms; nSent++; if (ms > sendMax) sendMax = ms; if (ms > 1000.0 / fps) nSlowSend++;
                    }
                    catch { stop.Set(); }
                    finally { GiveBack(b); }
                }
            }
            catch { stop.Set(); }
        }

        // quadro da captura (BGRA) -> cópia que o shader lê -> NV12 no tamanho de saída -> área de leitura (launcher 24: sem esperar)
        void Convert(IntPtr tex, int contentW, int contentH, IntPtr staging)
        {
            TexDesc d; Vt<DGetDesc>(tex, 10)(tex, out d);
            if (copyTex == IntPtr.Zero || d.Width != texW || d.Height != texH)
            {
                Rel(ref srv); Rel(ref copyTex);
                var cd = d; cd.MipLevels = 1; cd.ArraySize = 1; cd.SampleCount = 1; cd.SampleQuality = 0; cd.Usage = 0; cd.BindFlags = 0x8; cd.CPUAccessFlags = 0; cd.MiscFlags = 0;
                Ok(Vt<DCreateTexture2D>(dev, 5)(dev, ref cd, IntPtr.Zero, out copyTex), "CreateTexture2D");
                Ok(Vt<DCreateSRV>(dev, 7)(dev, copyTex, IntPtr.Zero, out srv), "CreateShaderResourceView");
                texW = d.Width; texH = d.Height; Rel(ref cs);
            }
            double nsx = Math.Min(1.0, (double)contentW / texW), nsy = Math.Min(1.0, (double)contentH / texH);
            if (cs == IntPtr.Zero || (uint)contentW != cW || (uint)contentH != cH || Math.Abs(nsx - sx) > 1e-6 || Math.Abs(nsy - sy) > 1e-6)
            {
                sx = nsx; sy = nsy; cW = (uint)contentW; cH = (uint)contentH;
                Shader();
            }
            copy(ctx, copyTex, tex);
            cssetShader(ctx, cs, IntPtr.Zero, 0);
            csSetSrv(ctx, 0, 1, new[] { srv });
            csSetSamp(ctx, 0, 1, new[] { samp });
            csSetUav(ctx, 0, 1, new[] { uav }, IntPtr.Zero);
            dispatch(ctx, (W / 4 + 7) / 8, (H / 2 + 7) / 8, 1);
            csSetUav(ctx, 0, 1, new[] { IntPtr.Zero }, IntPtr.Zero);
            csSetSrv(ctx, 0, 1, new[] { IntPtr.Zero });
            copy(ctx, staging, uavBuf);
            Vt<DVoid>(ctx, 111)(ctx); // launcher 24: Flush = a placa começa já (sem isso o pedido pode ficar parado no processador)
        }
    }
}

// launcher 24: conexão direta entre o programa e a página, só pra live (os quadros e o som do programa escolhido).
// Antes ia tudo pelo servidor web do Windows (HttpListener), e nele quem entrega os dados são linhas do próprio Windows em prioridade
// normal: com o jogo ocupando o processador inteiro, cada quadro (3 MB) esperava a vez por até 220 ms e a live caía de 60 pra ~15 fps,
// mesmo com o Concorde em prioridade alta. Numa tomada própria quem entrega é a linha do Concorde. Medido em 24/12/2026 com os 20
// núcleos do PC ocupados: 59,8 quadros por segundo e nenhum buraco.
// Segurança: só escuta dentro do PC (127.0.0.1), numa porta sorteada, e só aceita a página do Concorde (Origin) com a senha sorteada a
// cada abertura do programa, que a página pega em /api/direto. O caminho antigo continua valendo pra v53 e anteriores, e de reserva.
sealed class Direto : WebSocket
{
    static readonly object trava = new object();
    static readonly Task pronto = Task.FromResult(0);
    static TcpListener ouvido; static string senha = ""; static int entrando;

    // a porta e a senha pra página; a escuta só abre quando a primeira live pede
    public static string Json()
    {
        lock (trava)
        {
            try
            {
                if (ouvido == null)
                {
                    var b = new byte[24]; using (var r = new RNGCryptoServiceProvider()) r.GetBytes(b);
                    senha = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
                    var l = new TcpListener(IPAddress.Loopback, 0); l.ExclusiveAddressUse = true; l.Start(16);
                    var t = new Thread(() => Escuta(l)); t.IsBackground = true; t.Start();
                    ouvido = l;
                }
                return "{\"porta\":" + ((IPEndPoint)ouvido.LocalEndpoint).Port + ",\"senha\":\"" + senha + "\"}";
            }
            catch (Exception e) { Program.Log("conexão direta: " + e.Message); ouvido = null; return "{\"porta\":0}"; }
        }
    }
    static void Escuta(TcpListener l)
    {
        while (true)
        {
            Socket s;
            try { s = l.AcceptSocket(); }
            catch (Exception e)
            {
                var se = e as SocketException; if (se != null && se.SocketErrorCode == SocketError.ConnectionReset) continue; // quem ligou desistiu
                Program.Log("conexão direta parou: " + e.Message); // a próxima live abre outra
                lock (trava) if (ouvido == l) ouvido = null;
                try { l.Stop(); } catch { }
                return;
            }
            if (Interlocked.Increment(ref entrando) > 16) { Interlocked.Decrement(ref entrando); s.Close(); continue; }
            var t = new Thread(() => Atende(s)); t.IsBackground = true; t.SetApartmentState(ApartmentState.MTA); t.Start();
        }
    }
    static void Atende(Socket s)
    {
        string caminho = null; var q = new NameValueCollection(); bool ok = false;
        try
        {
            s.NoDelay = true; s.SendBufferSize = 4 << 20; s.ReceiveTimeout = 5000; s.SendTimeout = 30000; // 30 s sem a página ler = travou de vez
            ok = Aperto(s, q, out caminho);
            s.ReceiveTimeout = 0;
        }
        catch { ok = false; }
        finally { Interlocked.Decrement(ref entrando); }
        if (!ok) { try { s.Close(); } catch { } return; }
        var ws = new Direto(s);
        try
        {
            int pid;
            if (caminho == "/api/capture") ScreenCapture.Serve(ws, q);
            else if (int.TryParse(q["pid"], out pid) && pid >= 0) Program.StreamAppAudio(ws, pid);
        }
        catch (Exception e) { Program.Log("conexão direta: " + e.Message); }
        finally { ws.Abort(); }
    }
    // o começo da conversa: é mesmo a página do Concorde, com a senha certa?
    static bool Aperto(Socket s, NameValueCollection q, out string caminho)
    {
        caminho = null;
        var b = new byte[16384]; int n = 0, fim; string t = "";
        while ((fim = t.IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
        {
            if (n == b.Length) return false;
            int k = s.Receive(b, n, b.Length - n, SocketFlags.None); if (k <= 0) return false;
            n += k; t = Encoding.ASCII.GetString(b, 0, n);
        }
        var ls = t.Substring(0, fim).Split(new[] { "\r\n" }, StringSplitOptions.None);
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < ls.Length; i++) { int p = ls[i].IndexOf(':'); if (p > 0) h[ls[i].Substring(0, p).Trim()] = ls[i].Substring(p + 1).Trim(); }
        var pr = ls[0].Split(' ');
        if (pr.Length == 3 && pr[0] == "GET")
        {
            int i = pr[1].IndexOf('?'); caminho = i < 0 ? pr[1] : pr[1].Substring(0, i);
            if (i >= 0) foreach (string x in pr[1].Substring(i + 1).Split('&')) { int e = x.IndexOf('='); if (e > 0) q[Uri.UnescapeDataString(x.Substring(0, e))] = Uri.UnescapeDataString(x.Substring(e + 1)); }
        }
        string chave, origem, tipo;
        h.TryGetValue("Sec-WebSocket-Key", out chave); h.TryGetValue("Origin", out origem); h.TryGetValue("Upgrade", out tipo);
        bool minha = origem == "http://localhost:" + Program.Port;
        if (!minha || chave == null || !"websocket".Equals(tipo, StringComparison.OrdinalIgnoreCase) || senha.Length < 48 || q["k"] != senha || (caminho != "/api/capture" && caminho != "/api/appaudio"))
        {
            s.Send(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            return false;
        }
        string aceite; using (var sha = SHA1.Create()) aceite = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(chave + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        s.Send(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + aceite + "\r\n\r\n"));
        return true;
    }

    // ---------- a conexão em si, com a mesma cara da do Windows: o resto do programa não percebe a diferença ----------
    readonly Socket s; readonly object envio = new object(); readonly byte[] junto = new byte[8192];
    readonly ManualResetEvent acabou = new ManualResetEvent(false);
    volatile WebSocketState estado = WebSocketState.Open;
    Direto(Socket s) { this.s = s; }
    public override WebSocketState State { get { return estado; } }
    public override WebSocketCloseStatus? CloseStatus { get { return null; } }
    public override string CloseStatusDescription { get { return null; } }
    public override string SubProtocol { get { return null; } }
    public override void Dispose() { Abort(); }
    public override void Abort() { estado = WebSocketState.Aborted; try { s.Close(); } catch { } acabou.Set(); }

    void Tudo(byte[] b, int o, int n) { while (n > 0) { int k = s.Send(b, o, n, SocketFlags.None); if (k <= 0) throw new WebSocketException("fechou"); o += k; n -= k; } }
    void Manda(int op, byte[] b, int o, int n, int espera)
    {
        if (!Monitor.TryEnter(envio, espera)) throw new WebSocketException("ocupada");
        try
        {
            int h = 2; junto[0] = (byte)op;
            if (n < 126) junto[1] = (byte)n;
            else if (n < 65536) { junto[1] = 126; junto[2] = (byte)(n >> 8); junto[3] = (byte)n; h = 4; }
            else { junto[1] = 127; for (int i = 0; i < 8; i++) junto[2 + i] = (byte)((long)n >> (56 - 8 * i)); h = 10; }
            if (h + n <= junto.Length) { Buffer.BlockCopy(b, o, junto, h, n); Tudo(junto, 0, h + n); } // pequeno (som, avisos): vai de uma vez só
            else { Tudo(junto, 0, h); Tudo(b, o, n); }
        }
        catch { Abort(); throw; }
        finally { Monitor.Exit(envio); }
    }
    public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType tipo, bool fim, CancellationToken ct)
    {
        if (estado != WebSocketState.Open) throw new WebSocketException("fechada");
        Manda((fim ? 0x80 : 0) | (tipo == WebSocketMessageType.Text ? 1 : 2), b.Array, b.Offset, b.Count, 30000); return pronto;
    }
    byte[] Le(int n)
    {
        var b = new byte[n]; int o = 0;
        while (o < n) { int k = s.Receive(b, o, n - o, SocketFlags.None); if (k <= 0) throw new WebSocketException("a página fechou"); o += k; }
        return b;
    }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var c = Le(2); int op = c[0] & 15, n = c[1] & 127; bool fim = (c[0] & 0x80) != 0;
                if ((c[1] & 0x80) == 0 || n == 127) throw new WebSocketException("mensagem fora do padrão"); // a página só manda recado curto, sempre embaralhado
                if (n == 126) { var x = Le(2); n = x[0] << 8 | x[1]; }
                var m = Le(4); var d = Le(n); for (int i = 0; i < n; i++) d[i] ^= m[i & 3];
                if (op == 8)
                {
                    if (estado == WebSocketState.Open) { estado = WebSocketState.CloseReceived; try { Manda(0x88, d, 0, Math.Min(n, 125), 1000); } catch { } }
                    acabou.Set(); return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
                }
                if (op == 9) { Manda(0x8A, d, 0, Math.Min(n, 125), 1000); continue; }
                if (op == 10) continue;
                if (n > b.Count) throw new WebSocketException("mensagem grande demais");
                Buffer.BlockCopy(d, 0, b.Array, b.Offset, n);
                return Task.FromResult(new WebSocketReceiveResult(n, op == 2 ? WebSocketMessageType.Binary : WebSocketMessageType.Text, fim));
            }
        }
        catch { Abort(); throw; }
    }
    public override Task CloseOutputAsync(WebSocketCloseStatus st, string d, CancellationToken ct)
    {
        if (estado == WebSocketState.Open) { estado = WebSocketState.CloseSent; try { Manda(0x88, new[] { (byte)((int)st >> 8), (byte)(int)st }, 0, 2, 1000); } catch { } }
        return pronto;
    }
    public override Task CloseAsync(WebSocketCloseStatus st, string d, CancellationToken ct)
    {
        CloseOutputAsync(st, d, ct);
        acabou.WaitOne(800); // a página lê o que falta (ex.: o motivo do fim) e responde; só então fecha
        Abort(); return pronto;
    }
}

// launcher 24: as placas de vídeo deste PC. O navegador do app pode rodar na embutida (a do processador), deixando a principal pro jogo:
// a escolha fica no Launcher.cs (GpuArgs). Aqui só se descobre se o PC tem as duas.
static class Placas
{
    public class Placa { public string Nome; public uint Fab; public long Mem, Luid; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Desc1 // DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long Luid; public uint Flags;
    }
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr fac);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DEnumPref(IntPtr self, uint i, int pref, ref Guid riid, out IntPtr ad);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] delegate int DDesc1(IntPtr self, out Desc1 d);
    static T Vt<T>(IntPtr obj, int i) where T : class
    {
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), i * IntPtr.Size), typeof(T));
    }

    // placas de verdade, da que gasta menos energia pra que gasta mais (a mesma ordem que o navegador segue)
    static List<Placa> Lista()
    {
        var l = new List<Placa>(); IntPtr fac;
        var i6 = new Guid("c1b6694f-ff09-44a9-b03c-77900a0a1d17"); var ia = new Guid("29038f61-3839-4626-91fd-086879011a05");
        if (CreateDXGIFactory1(ref i6, out fac) < 0) return l; // Windows antigo: não tem essa lista
        try
        {
            for (uint i = 0; i < 16; i++)
            {
                IntPtr ad; if (Vt<DEnumPref>(fac, 29)(fac, i, 1, ref ia, out ad) < 0) break; // 1 = menor consumo primeiro
                try
                {
                    Desc1 d;
                    if (Vt<DDesc1>(ad, 10)(ad, out d) < 0 || (d.Flags & 3) != 0 || d.VendorId == 0x1414) continue; // placa remota ou de mentira
                    if (!l.Exists(x => x.Luid == d.Luid)) l.Add(new Placa { Nome = (d.Description ?? "").Trim(), Fab = d.VendorId, Mem = (long)d.DedicatedVideoMemory.ToUInt64(), Luid = d.Luid });
                }
                finally { Marshal.Release(ad); }
            }
        }
        finally { Marshal.Release(fac); }
        return l;
    }

    // tem uma embutida (Intel ou AMD, pouca memória própria) e uma principal (1,5 GB ou mais, e pelo menos o dobro da embutida)?
    public static bool Duas(out Placa leve, out Placa forte)
    {
        leve = null; forte = null;
        var l = Lista(); if (l.Count < 2) return false;
        const long MB = 1024 * 1024;
        Placa a = l[0], b = null;
        foreach (var x in l) if (b == null || x.Mem > b.Mem) b = x;
        if (a == b || (a.Fab != 0x8086 && a.Fab != 0x1002) || a.Mem > 2200 * MB || b.Mem < 1500 * MB || b.Mem < a.Mem * 2) return false;
        leve = a; forte = b; return true;
    }
}
