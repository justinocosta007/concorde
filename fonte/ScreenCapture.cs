// launcher 21: captura própria da tela/janela pra live, igual o Discord faz (sem a captura do navegador).
// O navegador captura pelo Windows com o ajuste padrão de "1 quadro a cada 1/60 s": num monitor de 144 Hz isso vira
// 1 quadro a cada 3 do monitor = 48 fps (medido em 21/12/2026). Aqui a captura pede "sem intervalo mínimo"
// (MinUpdateInterval = 0, Windows 11 24H2 em diante), solta 60 quadros por segundo certinhos, a placa de vídeo
// converte pro formato do vídeo (NV12) e cada quadro vai pro app por WebSocket (só a página do próprio Concorde).
// O app põe os quadros na live; o resto (codificar e mandar pros amigos) continua igual.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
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

    static readonly object current = new object();
    static Session live; // uma captura por vez (o app só transmite uma tela)

    // o app abriu ws://.../api/capture?src=...&w=&h=&fps= : captura até a conexão fechar
    public static void Serve(HttpListenerContext c)
    {
        WebSocket ws;
        try { ws = c.AcceptWebSocketAsync(null).Result.WebSocket; } catch { return; }
        var q = c.Request.QueryString;
        int w, h, fps;
        int.TryParse(q["w"], out w); int.TryParse(q["h"], out h); int.TryParse(q["fps"], out fps);
        var s = new Session(ws, q["src"] ?? "", Clamp(w, 160, 3840, 1920), Clamp(h, 90, 2160, 1080), Clamp(fps, 5, 60, 60));
        Session old;
        lock (current) { old = live; live = s; }
        if (old != null) old.Stop();
        try { s.Run(); }
        catch (Exception e) { Program.Log("captura: " + e.Message); s.Send("erro:" + e.Message); }
        finally
        {
            s.Stop();
            lock (current) if (live == s) live = null;
        }
    }
    static int Clamp(int v, int lo, int hi, int def) { return v <= 0 ? def : Math.Max(lo, Math.Min(hi, v)); }

    class Session
    {
        readonly WebSocket ws; readonly string src;
        volatile int maxW, maxH, fps;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly object gpu = new object();
        IntPtr dev, ctx, cs, samp, uavBuf, uav, staging, copyTex, srv;
        uint W, H, texW, texH, cW, cH; double sx = 1, sy = 1;
        int lastCW, lastCH;
        IDirect3DDevice device;
        GraphicsCaptureItem item;
        Direct3D11CaptureFramePool pool;
        GraphicsCaptureSession session;
        volatile bool resize;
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
                item.Closed += (s, e) => { Send("erro:a janela fechou"); stop.Set(); };
                pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
                pool.FrameArrived += (s, e) => { try { OnFrame(s); } catch (Exception ex) { Program.Log("captura (quadro): " + ex.Message); Send("erro:" + ex.Message); stop.Set(); } };
                session = pool.CreateCaptureSession(item);
                SetProp(session, "IsCursorCaptureEnabled", true);   // igual a captura do navegador: com o cursor
                try { AskBorderless(); } catch { } // Windows sem essa permissão: segue (com a moldura)
                SetProp(session, "IsBorderRequired", false);       // sem a moldura amarela em volta
                if (!SetProp(session, "MinUpdateInterval", TimeSpan.Zero)) Program.Log("captura: MinUpdateInterval indisponível");
                lock (gpu) Size(item.Size.Width, item.Size.Height);
                Send("ok:{\"w\":" + W + ",\"h\":" + H + ",\"kind\":\"" + (src.StartsWith("m:") ? "monitor" : "window") + "\"}");
                var sender = new Thread(SendLoop); sender.IsBackground = true; sender.Start(); // v50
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
                    if (isWin && !IsWindow(new IntPtr(hv))) { Send("erro:a janela fechou"); break; }
            }
            finally
            {
                try { if (session != null) session.Dispose(); } catch { }
                try { if (pool != null) pool.Dispose(); } catch { }
                lock (gpu)
                {
                    Rel(ref srv); Rel(ref copyTex); Rel(ref staging); Rel(ref uav); Rel(ref uavBuf); Rel(ref cs); Rel(ref samp);
                    Rel(ref ctx); Rel(ref dev);
                }
                try { if (ws.State == WebSocketState.Open) ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(1000); } catch { }
                Program.Log("captura própria: fim (" + nFrame + " quadros, " + nSkip + " pulados; envio " + (nSent > 0 ? sendSum / nSent : 0).ToString("0.0", CultureInfo.InvariantCulture) + " ms (máx " + sendMax.ToString("0", CultureInfo.InvariantCulture) + ", " + nSlowSend + " lentos); preparo " + (nFrame > 0 ? convSum / nFrame : 0).ToString("0.0", CultureInfo.InvariantCulture) + " ms (máx " + convMax.ToString("0", CultureInfo.InvariantCulture) + "))");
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
            Rel(ref uav); Rel(ref uavBuf); Rel(ref staging);
            uint bytes = W * H * 3 / 2;
            var bd = new BufDesc { ByteWidth = bytes, Usage = 0, BindFlags = 0x80, MiscFlags = 0x20 };
            Ok(Vt<DCreateBuffer>(dev, 3)(dev, ref bd, IntPtr.Zero, out uavBuf), "CreateBuffer");
            var ud = new UavDesc { Format = 39, ViewDimension = 1, FirstElement = 0, NumElements = bytes / 4, Flags = 1 };
            Ok(Vt<DCreateUAV>(dev, 8)(dev, uavBuf, ref ud, out uav), "CreateUnorderedAccessView");
            var sdesc = new BufDesc { ByteWidth = bytes, Usage = 3, CPUAccessFlags = 0x20000 };
            Ok(Vt<DCreateBuffer>(dev, 3)(dev, ref sdesc, IntPtr.Zero, out staging), "CreateBuffer (leitura)");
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
            using (var f = s.TryGetNextFrame())
            {
                if (f == null || stop.WaitOne(0)) return;
                var cz = f.ContentSize;
                // a janela mudou de tamanho: refaz a fila de quadros no tamanho novo
                if (cz.Width != lastCW || cz.Height != lastCH || resize)
                {
                    bool sizeChanged = cz.Width != lastCW || cz.Height != lastCH;
                    resize = false;
                    lock (gpu)
                    {
                        if (dev == IntPtr.Zero) return; // launcher 23 (C23): a captura já parou (corrida entre redimensionar e parar)
                        uint ow = W, oh = H;
                        Size(Math.Max(1, cz.Width), Math.Max(1, cz.Height));
                        if (W != ow || H != oh) Send("size:{\"w\":" + W + ",\"h\":" + H + "}");
                    }
                    if (sizeChanged) { s.Recreate(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, cz); return; }
                }
                // ritmo: 1 quadro a cada 1/fps (com folga de 3 ms); os outros quadros da tela ficam de fora
                double t = f.SystemRelativeTime.TotalMilliseconds, period = 1000.0 / fps;
                if (due == 0) due = t;
                if (t < due - 3.0) return;
                due += period; if (t - due > period) due = t + period;
                if (ws.State != WebSocketState.Open) return;
                byte[] buf = TakeBuf();
                if (buf == null) { nSkip++; return; } // v50: um indo e um esperando: este fica de fora (não acumula atraso)
                bool queued = false;
                lock (gpu)
                try
                {
                    if (dev == IntPtr.Zero || buf.Length != 32 + W * H * 3 / 2) return;
                    var acc = (IDirect3DDxgiInterfaceAccess)(object)f.Surface;
                    IntPtr tex = acc.GetInterface(ref IID_Tex2D);
                    var cw = Stopwatch.StartNew();
                    try { Convert(tex, cz.Width, cz.Height, buf); } finally { Marshal.Release(tex); }
                    double cms = cw.Elapsed.TotalMilliseconds; convSum += cms; if (cms > convMax) convMax = cms;
                    nFrame++;
                    BitConverter.GetBytes(W).CopyTo(buf, 0); BitConverter.GetBytes(H).CopyTo(buf, 4);
                    BitConverter.GetBytes((double)nFrame).CopyTo(buf, 8);
                    BitConverter.GetBytes((DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds).CopyTo(buf, 16);
                    BitConverter.GetBytes(t).CopyTo(buf, 24);
                    Enqueue(buf); queued = true;
                }
                catch { stop.Set(); throw; }
                finally { if (!queued) GiveBack(buf); }
            }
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
                        try { ws.SendAsync(new ArraySegment<byte>(b), WebSocketMessageType.Binary, true, CancellationToken.None).Wait(); }
                        finally { gate.Release(); }
                        double ms = sw.Elapsed.TotalMilliseconds; sendSum += ms; nSent++; if (ms > sendMax) sendMax = ms; if (ms > 1000.0 / fps) nSlowSend++;
                    }
                    catch { stop.Set(); }
                    finally { GiveBack(b); }
                }
            }
            catch { stop.Set(); }
        }

        // quadro da captura (BGRA) -> cópia que o shader lê -> NV12 no tamanho de saída -> memória
        void Convert(IntPtr tex, int contentW, int contentH, byte[] buf)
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
            Mapped m; Ok(map(ctx, staging, 0, 1, 0, out m), "Map");
            try { Marshal.Copy(m.pData, buf, 32, (int)(W * H * 3 / 2)); } finally { unmap(ctx, staging, 0); }
        }
    }
}
