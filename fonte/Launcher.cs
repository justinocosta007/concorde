// TelaCall: serve o app em http://localhost e abre numa janela própria do Edge/Chrome.
// Com --startup (quando abre junto com o Windows) a janela já começa minimizada.
using System;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("CROCOLISO")]
[assembly: AssemblyProduct("CROCOLISO")]
[assembly: AssemblyDescription("Call com amigos e compartilhar tela")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)] // launcher 29: as DLLs do Windows vêm só da pasta do Windows, nunca de um arquivo com o mesmo nome ao lado do programa

// launcher 29: enquanto o programa captura a tela ou o som, um ícone aparece perto do relógio. A captura própria não tem a borda nem a barra do
// navegador avisando: assim dá pra ver que está ligada, e que desligou.
static class Aviso
{
    static readonly object t = new object(); static int n; static bool ligado;
    public static void Muda(int d)
    {
        lock (t)
        {
            n += d; if (ligado || n <= 0) return;
            try { var th = new Thread(Laco); th.IsBackground = true; th.SetApartmentState(ApartmentState.STA); th.Start(); ligado = true; } catch { }
        }
    }
    static void Laco()
    {
        try
        {
            using (var ic = new NotifyIcon())
            {
                ic.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); ic.Text = "CROCOLISO: capturando a tela ou o som deste PC";
                var tm = new System.Windows.Forms.Timer(); tm.Interval = 500;
                tm.Tick += (s, e) => { bool v; lock (t) v = n > 0; if (ic.Visible != v) { ic.Visible = v; Program.Log("aviso de captura: " + (v ? "ligado" : "desligado")); } };
                tm.Start(); Application.Run();
            }
        }
        catch (Exception e) { Program.Log("aviso de captura: " + e.Message); }
    }
}

static class Program
{
    internal const int Port = 47821; // porta fixa: mantém amigos e permissões salvos entre aberturas
    static readonly string Url = "http://localhost:" + Port + "/";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "Concorde";
    const string AppName = "CROCOLISO"; // launcher 26: nome novo. Por dentro tudo continua "Concorde" (pasta, registro, .exe, concorde://) pra ninguém perder nada
    static readonly string[] OldRunNames = { "Programa call dos liseiro", "TelaCall" }; // nomes antigos do app
    // os nomes internos (pasta de dados, porta) continuam "TelaCall" pra não perder amigos e mensagens já salvos

    static readonly string DataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TelaCall");
    static readonly string CachePath = Path.Combine(DataRoot, "app.html"); // versão nova do app baixada da internet
    static readonly string SigPath = Path.Combine(DataRoot, "app.assinatura.json"); // launcher 29: a assinatura dessa versão
    static readonly string DataDir = Path.Combine(DataRoot, "Navegador");  // perfil do navegador do app
    // Documentos\Concorde: com o OneDrive ligado vai pra nuvem (formatou o PC, as contas continuam lá)
    static readonly string CloudDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Concorde");
    static string AccountUser(string u) { return u != null && Regex.IsMatch(u, "^[a-z0-9]{3,20}$") ? u : null; }
    // a cópia é desta conta? (olha o usuário dentro do "tc-me", não o dos cofres dos amigos)
    // ---------- launcher 18: cópias da conta protegidas ----------
    // As cópias DESTE PC ficam criptografadas pelo Windows (DPAPI): só o seu usuário do Windows abre (o Concorde
    // continua restaurando sozinho). As do OneDrive vão criptografadas com a SENHA da conta pelo próprio app
    // ("tc-enc"); sem a senha não servem pra nada. Arquivos antigos (texto puro) continuam sendo lidos.
    const string Dpapi = "DPAPI1:";
    static readonly byte[] DpapiExtra = Encoding.UTF8.GetBytes("Concorde-conta");
    static string ReadAcc(string path)
    {
        string t = File.ReadAllText(path, Encoding.UTF8);
        if (!t.StartsWith(Dpapi)) return t;
        byte[] b = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(t.Substring(Dpapi.Length)), DpapiExtra,
            System.Security.Cryptography.DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(b);
    }
    static void WriteLocal(string path, string json)
    {
        byte[] b = System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(json), DpapiExtra,
            System.Security.Cryptography.DataProtectionScope.CurrentUser);
        SafeWrite(path, Dpapi + Convert.ToBase64String(b));
    }
    static bool IsEnvelope(string json) { return json.StartsWith("{\"tc-enc\":"); }
    static bool IsAccountOf(string json, string user)
    {
        if (IsEnvelope(json)) return json.Contains("\"u\":\"" + user + "\"");
        int i = json.IndexOf("\"tc-me\":\""); if (i < 0) return false;
        int end = json.IndexOf("}\"", i); if (end < 0) end = json.Length;
        return json.IndexOf("\\\"user\\\":\\\"" + user + "\\\"", i, end - i) >= 0;
    }
    // grava num .tmp e troca pelo arquivo de uma vez (nunca fica pela metade). Apagar e renomear falhava quando
    // o Windows (antivírus, indexação) estava com o arquivo aberto: o arquivo antigo ficava e o novo se perdia.
    static void SafeWrite(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string tmp = path + ".tmp";
        for (int i = 0; ; i++)
        {
            try
            {
                File.WriteAllText(tmp, text, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null, true);
                else File.Move(tmp, path);
                if (File.ReadAllText(path, Encoding.UTF8).Length != text.Length) throw new IOException("não gravou");
                return;
            }
            catch
            {
                // launcher 23 (auditoria v51, C19): na última tentativa só copia o .tmp se ele tiver EXATAMENTE o texto novo.
                // Antes copiava sem conferir: com disco cheio (ou .tmp velho/travado) trocava o arquivo bom por um vazio ou
                // velho e ainda dizia que tinha dado certo.
                if (i >= 4)
                {
                    bool tmpOk = false;
                    try { tmpOk = File.Exists(tmp) && File.ReadAllText(tmp, Encoding.UTF8) == text; } catch { }
                    if (!tmpOk) throw;
                    File.Copy(tmp, path, true);
                    if (File.ReadAllText(path, Encoding.UTF8) != text) throw new IOException("não gravou");
                    try { File.Delete(tmp); } catch { }
                    return;
                }
                Thread.Sleep(150 * (i + 1));
            }
        }
    }
    // uma cópia por dia em historico\ (guarda 14 dias): se algo der errado, dá pra voltar pra de ontem
    static void DailyCopy(string json, string user)
    {
        try
        {
            string dir = Path.Combine(DataRoot, "historico");
            string f = Path.Combine(dir, (user ?? "conta") + "-" + DateTime.Now.ToString("yyyy-MM-dd") + ".json");
            if (File.Exists(f) && ReadAcc(f).Length > json.Length) return; // a do dia que tem mais coisa fica
            WriteLocal(f, json);
            foreach (var old in Directory.GetFiles(dir, "*.json"))
                if ((DateTime.Now - File.GetLastWriteTime(old)).TotalDays > 14) File.Delete(old);
        }
        catch { }
    }
    // ---------- launcher 16: proteção extra da conta ----------
    static readonly string[] HistDirs = { "historico", "geracoes", "guardadas" };
    // código da conta (o "code" de dentro do "tc-me"), ou null se a cópia não tiver
    static string CodeOf(string json)
    {
        int i = json.IndexOf("\"tc-me\":\""); if (i < 0) return null;
        int end = json.IndexOf("}\"", i); if (end < 0) end = json.Length;
        var m = Regex.Match(json.Substring(i, end - i), "\\\\\"code\\\\\":\\\\\"([A-Z0-9]{6})\\\\\"");
        return m.Success ? m.Groups[1].Value : null;
    }
    static DateTime shrinkSince = DateTime.MinValue;
    // a cópia nova perdeu mais da metade do que a guardada tinha (mesma conta)? segura por 1 h; depois aceita e guarda a grande
    static string ShrinkCheck(string file, string json)
    {
        try
        {
            if (!File.Exists(file)) return null;
            string old = ReadAcc(file);
            if (CodeOf(old) != CodeOf(json) || json.Length >= old.Length / 2) { shrinkSince = DateTime.MinValue; return null; }
            if (shrinkSince == DateTime.MinValue) shrinkSince = DateTime.Now;
            if ((DateTime.Now - shrinkSince).TotalMinutes < 60) return "nova " + json.Length + " bytes, guardada " + old.Length + " bytes";
            WriteLocal(Path.Combine(DataRoot, "guardadas", "conta-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"), old);
            Log("backup menor aceito depois de 1 h; a cópia grande ficou em guardadas\\");
            shrinkSince = DateTime.MinValue;
            return null;
        }
        catch (Exception e) { Log("ShrinkCheck: " + e.Message); return null; }
    }
    // uma cópia a cada 30 min em geracoes\ (guarda as 12 últimas = 6 horas), além da cópia por dia
    static void Generation(string file, bool force = false)
    {
        try
        {
            if (!File.Exists(file)) return;
            string dir = Path.Combine(DataRoot, "geracoes");
            Directory.CreateDirectory(dir);
            var list = Directory.GetFiles(dir, "conta-*.json"); Array.Sort(list);
            if (!force && list.Length > 0 && (DateTime.Now - File.GetLastWriteTime(list[list.Length - 1])).TotalMinutes < 30) return;
            SafeWrite(Path.Combine(dir, "conta-" + DateTime.Now.ToString(force ? "yyyyMMdd-HHmmss" : "yyyyMMdd-HHmm") + ".json"), File.ReadAllText(file, Encoding.UTF8)); // cópia do arquivo como está (já protegido)
            list = Directory.GetFiles(dir, "conta-*.json"); Array.Sort(list);
            for (int i = 0; i < list.Length - 12; i++) try { File.Delete(list[i]); } catch { }
        }
        catch (Exception e) { Log("Generation: " + e.Message); }
    }
    // registro do que deu errado (sem mensagens nem senhas), pra entender problema de quem não consegue conectar/atualizar
    static readonly object logLock = new object();
    public static void Log(string s)
    {
        try
        {
            lock (logLock)
            {
                Directory.CreateDirectory(DataRoot);
                string f = Path.Combine(DataRoot, "log.txt");
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024) File.Copy(f, Path.Combine(DataRoot, "log.anterior.txt"), true);
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + s + "\r\n", Encoding.UTF8);
            }
        }
        catch { }
        if (!s.StartsWith("prévia de link")) Registro(new[] { DateTime.Now.ToString("HH:mm:ss.fff") + "  programa  " + Regex.Replace(s, @"[A-Za-z]:\\Users\\[^\\""']+", @"C:\Users\...") }); // o endereço do link não vai pro registro
    }
    // ---------- launcher 25: REGISTRO do que aconteceu (live, quedas, conexões, erros), pra entender um problema depois que ele passou ----------
    // Um arquivo por dia em TelaCall\registro, só neste PC: 7 dias, no máximo 4 MB por dia. A página já manda sem nomes, mensagens, códigos nem IPs.
    static readonly string RegDir = Path.Combine(DataRoot, "registro");
    static readonly object regLock = new object();
    static string regDia = "";
    static void Registro(string[] linhas)
    {
        try
        {
            lock (regLock)
            {
                Directory.CreateDirectory(RegDir);
                string dia = DateTime.Now.ToString("yyyy-MM-dd"), f = Path.Combine(RegDir, dia + ".txt");
                if (dia != regDia)
                {
                    regDia = dia;
                    foreach (string v in Directory.GetFiles(RegDir, "????-??-??.txt"))
                    {
                        DateTime d;
                        if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(v), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out d) && d < DateTime.Today.AddDays(-7)) try { File.Delete(v); } catch { }
                    }
                }
                if (File.Exists(f) && new FileInfo(f).Length > 4 * 1024 * 1024) return;
                var sb = new StringBuilder();
                foreach (string l in linhas) { string x = Regex.Replace(l, @"[\x00-\x1f\x7f]+", " ").TrimEnd(); if (x.Length > 0) sb.Append(x.Length > 800 ? x.Substring(0, 800) : x).Append("\r\n"); }
                File.AppendAllText(f, sb.ToString(), Encoding.UTF8);
            }
        }
        catch { }
    }
    // o fim do registro (hoje e, se for pouco, ontem), pro botão "Copiar registro"
    static string RegistroFim()
    {
        const int MAX = 120 * 1024;
        string tudo = "";
        lock (regLock)
        {
            if (!Directory.Exists(RegDir)) return "";
            string[] l = Directory.GetFiles(RegDir, "????-??-??.txt"); Array.Sort(l);
            for (int i = l.Length - 1; i >= 0 && i >= l.Length - 2 && tudo.Length < MAX; i--)
                tudo = "=== " + Path.GetFileNameWithoutExtension(l[i]) + " ===\r\n" + File.ReadAllText(l[i], Encoding.UTF8) + tudo;
        }
        if (tudo.Length <= MAX) return tudo;
        int p = tudo.IndexOf('\n', tudo.Length - MAX);
        return "(só o final)\r\n" + tudo.Substring(p + 1);
    }
    // durante a live, a cada 10 s: quanto do PC está em uso (a causa mais comum de live ruim com jogo pesado)
    [StructLayout(LayoutKind.Sequential)] struct MEMSTAT { public uint len, load; public ulong total, livre, a, b, c, d, e; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MEMSTAT m);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long parado, out long nucleo, out long usuario);
    static long cpuP, cpuT;
    static void RegistraPc(bool primeira)
    {
        long p, k, u; if (!GetSystemTimes(out p, out k, out u)) return;
        long t = k + u, dp = p - cpuP, dt = t - cpuT; cpuP = p; cpuT = t; // o tempo do núcleo já inclui o parado
        if (primeira || dt <= 0) return;
        var m = new MEMSTAT(); m.len = (uint)Marshal.SizeOf(typeof(MEMSTAT)); GlobalMemoryStatusEx(ref m);
        Registro(new[] { DateTime.Now.ToString("HH:mm:ss.fff") + "  PC        processador " + (100 - 100 * dp / dt) + "%, memória livre " + (m.livre / 1073741824.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " de " + (m.total / 1073741824.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " GB" });
    }
    // página do app inteira? (versão lida e o arquivo termina em </html>; um arquivo cortado ao meio não passa)
    static bool ValidPage(byte[] b)
    {
        if (b == null || b.Length < 100000 || ParseVersion(b) <= 0) return false;
        string tail = Encoding.UTF8.GetString(b, b.Length - 200, 200);
        return tail.IndexOf("</html>", StringComparison.OrdinalIgnoreCase) >= 0;
    }
    static string Newest(string a, string b)
    {
        bool ea = File.Exists(a), eb = File.Exists(b);
        if (!ea) return eb ? b : null;
        if (!eb) return a;
        return File.GetLastWriteTimeUtc(a) >= File.GetLastWriteTimeUtc(b) ? a : b;
    }
    static volatile byte[] html;
    static volatile int servedVersion;
    static readonly object updLock = new object();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool SetDllDirectory(string p);
    [DllImport("kernel32.dll")] static extern bool SetDefaultDllDirectories(uint f);

    [STAThread]
    static void Main(string[] args)
    {
        // launcher 29: não procura DLL na pasta de onde foi aberto.
        try { SetDllDirectory(""); if (Setup.IsInstaller(args)) SetDefaultDllDirectories(0x800); } catch { } // 0x800 = System32
        // launcher 23 (C24): se o programa cair por um erro não tratado, o motivo fica no log (antes sumia sem rastro)
        AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { Log("erro fatal: " + e.ExceptionObject); } catch { } };
        // launcher 25: aberto por um link concorde://. Só o convite vale: o resto da linha de comando é ignorado (um site mal
        // intencionado não consegue pôr "--desinstalar" ou "/silencioso" junto do link)
        bool porLink = args.Length > 0 && args[0] == "--link";
        string conv = porLink ? LeConvite(args.Length > 1 ? args[1] : null) : LeConvite(Environment.GetEnvironmentVariable(ConviteVar));
        if (porLink) args = new string[0];
        Environment.SetEnvironmentVariable(ConviteVar, null);
        if (Array.IndexOf(args, "--desinstalar") >= 0) { Uninstall(Array.IndexOf(args, "--silencioso") >= 0); return; }
        if (Setup.IsInstaller(args)) { Setup.Run(args); return; } // concorde-setup.exe: este mesmo arquivo instala
        bool startup = Array.IndexOf(args, "--startup") >= 0;
        bool updated = Array.IndexOf(args, "--updated") >= 0;
        bool created;
        using (var mutex = new Mutex(true, "TelaCall-single-instance", out created))
        {
            // acabou de se atualizar: espera a versão velha terminar de fechar
            if (!created && updated)
            {
                try { created = mutex.WaitOne(15000); } catch (AbandonedMutexException) { created = true; }
            }
            if (!created)
            {
                if (porLink && EntregaConvite(conv)) { MostraJanela(); return; } // launcher 25: o Concorde aberto recebe o convite
                if (!startup) MessageBox.Show("O " + AppName + " já está aberto.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            try { File.Delete(Application.ExecutablePath + ".old"); } catch { }

            // se o .exe mudou de pasta, a inicialização com o Windows passa a apontar pro lugar novo
            if (AutostartEnabled()) SetAutostart(true);
            RegistraLink(); // launcher 25
            Setup.NomeNovo(); // launcher 26
            GuardaConvite(conv);

            LoadHtml();
            // launcher 23 (C22): acabou de se atualizar: nesta abertura não troca o .exe de novo. Se o site anunciar um número
            // que o .exe novo não tem (erro de quem publica), antes trocava e reabria sem parar.
            if (updated) exeReplaced = true;
            // toda vez que abre: procura atualização. Se o próprio .exe mudou, troca e abre o novo.
            if (CheckUpdates() == 2)
            {
                mutex.ReleaseMutex();
                var again = new ProcessStartInfo(Application.ExecutablePath, (startup ? "--startup " : "") + "--updated");
                again.UseShellExecute = false;
                if (conv != null) again.EnvironmentVariables[ConviteVar] = conv; // launcher 25: o convite não se perde na atualização
                Process.Start(again);
                return;
            }

            var listener = new HttpListener();
            listener.Prefixes.Add(Url);
            try { listener.Start(); }
            catch (Exception e)
            {
                MessageBox.Show("Não foi possível iniciar o " + AppName + " (porta " + Port + " em uso).\n\n" + e.Message,
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            var server = new Thread(() => Serve(listener));
            server.IsBackground = true;
            GravaChaveConvite(); server.Start();

            string dataDir = DataDir;
            string browser = FindBrowser();
            if (browser == null)
            {
                Process.Start(Url + "?s=" + entrada); // launcher 29
                MessageBox.Show("O " + AppName + " abriu no seu navegador.\nFeche esta mensagem só quando quiser encerrar.",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                listener.Stop();
                return;
            }

            // launcher 19 (L1): com a janela do Concorde escondida (minimizada ou atrás do jogo), o Edge freava o app:
            // os relógios da página passavam a rodar 1 vez por segundo (medido: 1/s em vez de 10/s) e o processo podia
            // perder prioridade. As duas opções novas desligam esse freio. A terceira que a auditoria sugeria
            // (--disable-backgrounding-occluded-windows) ficou de FORA de propósito: medida em 18/12/2026, não mudou o fps
            // da live e fez o app continuar se desenhando atrás do jogo (uns 20% de um núcleo a mais, à toa).
            var psi = new ProcessStartInfo(browser,
                "--app=" + Url + "?s=" + entrada + " --user-data-dir=\"" + dataDir + "\" --no-first-run --no-default-browser-check --window-size=1280,800" +
                " --autoplay-policy=no-user-gesture-required" +
                " --disable-renderer-backgrounding --disable-background-timer-throttling" + GpuArgs());
            psi.UseShellExecute = false;
            Process.Start(psi);
            var bar = new Thread(HideShareBar); bar.IsBackground = true; bar.Start();
            var prio = new Thread(LivePriorityLoop); prio.IsBackground = true; prio.Start(); // launcher 19: prioridade durante a live

            if (startup) MinimizeWhenReady(dataDir);

            // fica rodando enquanto a janela do app existir
            Thread.Sleep(5000);
            // logo depois de instalar/atualizar, o Edge antigo ainda pode estar fechando e "engolir" a janela nova: abre de novo
            for (int i = 0; i < 2 && !BrowserRunning(dataDir); i++) { Thread.Sleep(2000); if (!BrowserRunning(dataDir)) { Process.Start(psi); Thread.Sleep(5000); } }
            int misses = 0;
            while (misses < 2)
            {
                Thread.Sleep(3000);
                if (BrowserRunning(dataDir)) misses = 0; else misses++;
            }
            listener.Stop();
            // launcher 25: o link chegou bem na hora em que a janela fechava: abre de novo com ele
            string sobrou = ConviteRecente();
            if (sobrou != null)
            {
                mutex.ReleaseMutex();
                var de_novo = new ProcessStartInfo(Application.ExecutablePath, "--updated") { UseShellExecute = false };
                de_novo.EnvironmentVariables[ConviteVar] = sobrou;
                Process.Start(de_novo);
            }
        }
    }

    // ---------- launcher 29: só o app fala com o programa ----------
    // O pedido tem de trazer a chave sorteada nesta abertura (vai num cookie que nem a página lê) ou vir do próprio
    // navegador do app: o Windows diz qual processo abriu a conexão. São dois caminhos pra um cobrir o outro (antivírus que fica no meio da
    // conexão, navegador que perdeu o cookie).
    static readonly string sessao = Sorteio(), entrada = Sorteio(), Biscoito = "crocoliso_" + Port;
    static DateTime entradaUsada = DateTime.MinValue;
    static string Sorteio()
    {
        var b = new byte[24]; using (var r = new System.Security.Cryptography.RNGCryptoServiceProvider()) r.GetBytes(b);
        return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }
    // a chave que vai no endereço ao abrir a janela: vale até ser usada e mais 20 s (o navegador pode pedir a página duas vezes)
    static bool EntradaVale(string s)
    {
        lock (gpuLock)
        {
            if (s != entrada || (entradaUsada != DateTime.MinValue && (DateTime.UtcNow - entradaUsada).TotalSeconds > 20)) return false;
            if (entradaUsada == DateTime.MinValue) entradaUsada = DateTime.UtcNow;
            return true;
        }
    }
    static void PoeBiscoito(HttpListenerContext c) { c.Response.Headers["Set-Cookie"] = Biscoito + "=" + sessao + "; Path=/; HttpOnly; SameSite=Strict"; }
    static bool Autorizado(HttpListenerRequest r)
    {
        try { var k = r.Cookies[Biscoito]; if (k != null && k.Value == sessao) return true; } catch { }
        return DoApp(DonoDaConexao(r));
    }
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr t, ref int tam, bool ordem, int familia, int classe, uint r);
    // qual processo está do outro lado desta conexão (0 = não achou)
    static int DonoDaConexao(HttpListenerRequest req)
    {
        try
        {
            // confere endereço e porta dos dois lados da conexão
            IPEndPoint de = req.RemoteEndPoint, para = req.LocalEndPoint;
            byte[] ea = de.Address.GetAddressBytes(), pa = para.Address.GetAddressBytes();
            bool v6 = de.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            int tam = 0, passo = v6 ? 56 : 24, pl = v6 ? 20 : 8, pr = v6 ? 44 : 16, el = v6 ? 0 : 4, er = v6 ? 24 : 12, dono = v6 ? 52 : 20;
            for (int vez = 0; vez < 4; vez++)
            {
                GetExtendedTcpTable(IntPtr.Zero, ref tam, false, v6 ? 23 : 2, 4, 0); tam += 4096; // 4 = conexões, com o processo
                IntPtr m = Marshal.AllocHGlobal(tam);
                try
                {
                    if (GetExtendedTcpTable(m, ref tam, false, v6 ? 23 : 2, 4, 0) != 0) continue;
                    int n = Marshal.ReadInt32(m);
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr l = m + 4 + i * passo;
                        if (Porta(Marshal.ReadInt32(l, pl)) == de.Port && Porta(Marshal.ReadInt32(l, pr)) == Port && Iguais(l, el, ea) && Iguais(l, er, pa)) return Marshal.ReadInt32(l, dono);
                    }
                    return 0;
                }
                finally { Marshal.FreeHGlobal(m); }
            }
        }
        catch (Exception e) { LogOnce("dono da conexão: " + e.Message); }
        return 0;
    }
    static bool Iguais(IntPtr l, int onde, byte[] b) { for (int i = 0; i < b.Length; i++) if (Marshal.ReadByte(l, onde + i) != b[i]) return false; return true; }
    static int Porta(int x) { return ((x & 0xFF) << 8) | ((x >> 8) & 0xFF); }
    // este processo é o navegador do app? (guarda a resposta: o número do processo só vale junto com a hora em que ele abriu)
    static readonly System.Collections.Generic.Dictionary<int, long[]> vistos = new System.Collections.Generic.Dictionary<int, long[]>();
    static bool DoApp(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            long abriu;
            using (var p = Process.GetProcessById(pid))
            {
                if (p.ProcessName != "msedge" && p.ProcessName != "chrome") return false;
                abriu = p.StartTime.Ticks; // de outro usuário do Windows: dá erro e não passa
            }
            long[] v;
            lock (vistos) if (vistos.TryGetValue(pid, out v) && v[0] == abriu && (v[1] == 1 || (DateTime.UtcNow.Ticks - v[2]) < TimeSpan.TicksPerSecond * 10)) return v[1] == 1;
            bool meu = false;
            using (var q = new ManagementObjectSearcher("SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
            foreach (ManagementObject p in q.Get()) { var cmd = p["CommandLine"] as string; meu = cmd != null && cmd.IndexOf(DataDir, StringComparison.OrdinalIgnoreCase) >= 0; }
            lock (vistos) { if (vistos.Count > 200) vistos.Clear(); vistos[pid] = new[] { abriu, meu ? 1L : 0L, DateTime.UtcNow.Ticks }; }
            return meu;
        }
        catch { return false; }
    }
    // o que a página mandou, sem deixar um corpo gigante encher a memória (null = passou do limite)
    static string LeCorpo(HttpListenerRequest r, int max)
    {
        if (r.ContentLength64 > max) return null;
        using (var ms = new MemoryStream())
        {
            var b = new byte[65536]; int n;
            while ((n = r.InputStream.Read(b, 0, b.Length)) > 0) { if (ms.Length + n > max) return null; ms.Write(b, 0, n); }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    // ---------- launcher 25: link de convite que abre o programa ----------
    // O site chama concorde://convite?c=CODIGO&k=CHAVE&r=RELAY. O Windows abre o Concorde.exe com --link "<endereço>". Aqui só passa
    // o que tem exatamente esse formato; a página do app busca em /api/convite e entra no servidor.
    const string Esquema = "concorde", ConviteVar = "CONCORDE_LINK";
    static readonly object conviteLock = new object();
    static string convite; static DateTime conviteEm;
    static Match ConviteRx(string s)
    {
        return Regex.Match(s ?? "", @"\A" + Esquema + @"://convite/?\?c=([A-Z0-9]{6})(?:&k=([A-Z2-9]{16}))?(?:&r=([A-Za-z0-9_-]{1,1500}))?\z", RegexOptions.CultureInvariant);
    }
    static string LeConvite(string s) { return s != null && s.Length < 1700 && ConviteRx(s).Success ? s : null; }
    static bool GuardaConvite(string s)
    {
        if (LeConvite(s) == null) return false;
        lock (conviteLock) { convite = s; conviteEm = DateTime.UtcNow; }
        return true;
    }
    // launcher 29: quem entrega o convite prova que é deste usuário do Windows: lê a chave desta abertura na pasta de dados dele
    static readonly string ConviteChave = Path.Combine(DataRoot, "convite.chave"), chaveConvite = Sorteio();
    static void GravaChaveConvite() { try { File.WriteAllText(ConviteChave, chaveConvite); } catch (Exception e) { Log("chave do convite: " + e.Message); } }
    static string ConviteRecente() { lock (conviteLock) return convite != null && (DateTime.UtcNow - conviteEm).TotalSeconds < 20 ? convite : null; }
    // a página pegou: entrega uma vez só
    static string ConviteJson()
    {
        string s; lock (conviteLock) { s = convite; convite = null; }
        if (s == null) return "{}";
        var m = ConviteRx(s);
        return "{\"c\":\"" + m.Groups[1].Value + "\",\"k\":\"" + m.Groups[2].Value + "\",\"r\":\"" + m.Groups[3].Value + "\"}";
    }
    // o Concorde já está aberto: passa o convite pra ele (espera um pouco se ele ainda estiver ligando)
    static bool EntregaConvite(string s)
    {
        if (s == null) return true; // link estranho: só mostra a janela
        for (int i = 0; i < 8; i++)
        {
            try
            {
                var r = (System.Net.HttpWebRequest)WebRequest.Create(Url + "api/convite");
                r.Method = "POST"; r.Proxy = null; r.Timeout = 4000; r.Headers["X-TelaCall"] = "1";
                try { r.Headers["X-Chave"] = File.ReadAllText(ConviteChave).Trim(); } catch { }
                byte[] b = Encoding.ASCII.GetBytes(s); r.ContentLength = b.Length;
                using (var o = r.GetRequestStream()) o.Write(b, 0, b.Length);
                using (var a = (HttpWebResponse)r.GetResponse()) return a.StatusCode == HttpStatusCode.OK;
            }
            catch (WebException e) { if (e.Response != null) return false; Thread.Sleep(1000); }
            catch { return false; }
        }
        return false;
    }
    static void MostraJanela()
    {
        for (int i = 0; i < 4; i++)
        {
            IntPtr h = JanelaDoApp(DataDir);
            if (h != IntPtr.Zero) { if (IsIconic(h)) ShowWindow(h, 9); SetForegroundWindow(h); return; } // 9 = desfaz o minimizar
            Thread.Sleep(700);
        }
    }
    // registra concorde:// só pra este usuário do Windows (sem administrador); se o .exe mudou de pasta, aponta pro lugar novo
    static void RegistraLink()
    {
        try
        {
            string cmd = "\"" + Application.ExecutablePath + "\" --link \"%1\"", raiz = @"Software\Classes\" + Esquema;
            using (var k = Registry.CurrentUser.OpenSubKey(raiz + @"\shell\open\command")) if (k != null && (k.GetValue("") as string) == cmd) return;
            using (var k = Registry.CurrentUser.CreateSubKey(raiz)) { k.SetValue("", "URL:CROCOLISO"); k.SetValue("URL Protocol", ""); }
            using (var k = Registry.CurrentUser.CreateSubKey(raiz + @"\DefaultIcon")) k.SetValue("", "\"" + Application.ExecutablePath + "\",0");
            using (var k = Registry.CurrentUser.CreateSubKey(raiz + @"\shell\open\command")) k.SetValue("", cmd);
        }
        catch (Exception e) { Log("link concorde://: " + e.Message); }
    }
    public static void EsqueceLink() { try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + Esquema, false); } catch { } }

    // ---------- launcher 24: em qual placa de vídeo o app roda ----------
    // PC com duas placas (a do jogo e a embutida no processador): o app abre na EMBUTIDA e a principal fica livre pro jogo. É na placa
    // do app que a live é codificada. Medido em 24/12/2026 com jogo pesado: na placa do jogo, ~250 ms por quadro; na embutida, 7 ms.
    // Volta segura: a página confirma que abriu bem (prova=ok). Três aberturas sem confirmar, ou a página avisando que a embutida não
    // dá conta (prova=ruim), e o Concorde volta sozinho pra principal. A pessoa também pode escolher nas configurações (modo=principal).
    static readonly string GpuFile = Path.Combine(DataRoot, "placa.txt");
    static readonly object gpuLock = new object();
    static Placas.Placa gpuLeve, gpuForte;
    static bool gpuEmbutida; // esta abertura pediu a embutida?
    static string gpuModo = "auto", gpuProva = "0", gpuMotivo = "", gpuSalva = "";
    static void GpuLe()
    {
        try
        {
            if (!File.Exists(GpuFile)) return;
            foreach (string l in File.ReadAllLines(GpuFile, Encoding.UTF8))
            {
                int i = l.IndexOf('='); if (i < 1) continue;
                string k = l.Substring(0, i), v = l.Substring(i + 1);
                if (k == "modo") gpuModo = v == "principal" ? v : "auto";
                else if (k == "prova" && Regex.IsMatch(v, "^(ok|ruim|[0-9])$")) gpuProva = v;
                else if (k == "motivo") gpuMotivo = v;
                else if (k == "placa") gpuSalva = v;
            }
        }
        catch (Exception e) { Log("placa.txt: " + e.Message); }
    }
    static void GpuGrava()
    {
        try { SafeWrite(GpuFile, "modo=" + gpuModo + "\r\nprova=" + gpuProva + "\r\nmotivo=" + gpuMotivo + "\r\nplaca=" + gpuSalva + "\r\n"); }
        catch (Exception e) { Log("placa.txt: " + e.Message); }
    }
    // o que vai a mais na linha de comando do navegador
    static string GpuArgs()
    {
        try
        {
            if (!Placas.Duas(out gpuLeve, out gpuForte)) return "";
            lock (gpuLock)
            {
                GpuLe();
                if (gpuSalva != gpuLeve.Nome) { gpuSalva = gpuLeve.Nome; gpuProva = "0"; gpuMotivo = ""; } // primeira vez, ou a placa mudou: testa de novo
                if (gpuModo == "principal" || gpuProva == "ruim") return "";
                if (gpuProva != "ok")
                {
                    int n = int.Parse(gpuProva) + 1;
                    if (n > 3)
                    {
                        gpuProva = "ruim"; gpuMotivo = "o app não confirmou que abriu bem na placa embutida"; GpuGrava();
                        Log("placa do app: volta pra principal (" + gpuMotivo + ")");
                        return "";
                    }
                    gpuProva = n.ToString(); GpuGrava();
                }
                gpuEmbutida = true;
            }
            Log("placa do app: embutida (" + gpuLeve.Nome + "); a principal (" + gpuForte.Nome + ") fica pro jogo");
            return " --force_low_power_gpu";
        }
        catch (Exception e) { Log("placas de vídeo: " + e.Message); return ""; }
    }
    static void GpuMuda(string modo, string prova, string motivo)
    {
        lock (gpuLock)
        {
            if (gpuLeve == null) return;
            if (modo == "principal") gpuModo = modo;
            else if (modo == "auto") { gpuModo = modo; gpuMotivo = ""; if (gpuProva == "ruim") gpuProva = "0"; } // quer tentar de novo
            else if (prova == "ok" && gpuEmbutida && gpuProva != "ruim") gpuProva = "ok";
            else if (prova == "ruim" && gpuEmbutida)
            {
                motivo = Regex.Replace(motivo ?? "", @"[\r\n]+", " ");
                gpuProva = "ruim"; gpuMotivo = motivo.Length > 160 ? motivo.Substring(0, 160) : motivo;
                Log("placa do app: na próxima abertura volta pra principal (" + gpuMotivo + ")");
            }
            else return;
            GpuGrava();
        }
    }
    static string GpuJson()
    {
        lock (gpuLock)
            return "{\"duas\":" + (gpuLeve != null ? "true" : "false") + ",\"embutida\":" + JsonEsc(gpuLeve != null ? gpuLeve.Nome : "") +
                ",\"principal\":" + JsonEsc(gpuForte != null ? gpuForte.Nome : "") + ",\"modo\":\"" + gpuModo + "\",\"prova\":\"" + gpuProva +
                "\",\"motivo\":" + JsonEsc(gpuMotivo) + ",\"uso\":\"" + (gpuEmbutida ? "embutida" : "principal") + "\"}";
    }

    // launcher 24: parâmetro do endereço que pode ter acento. O .NET lê os %C3%A3 no alfabeto antigo do Windows ("não" virava "nÃ£o"):
    // a busca de jogo com acento não achava e a prévia de link com acento falhava.
    static string Arg(HttpListenerContext c, string k)
    {
        string r = c.Request.RawUrl; int i = r.IndexOf('?');
        if (i >= 0) foreach (string x in r.Substring(i + 1).Split('&'))
            if (x.StartsWith(k + "=", StringComparison.Ordinal)) return Uri.UnescapeDataString(x.Substring(k.Length + 1).Replace('+', ' '));
        return null;
    }

    // ---------- atualização ----------
    static int ParseVersion(byte[] b)
    {
        var m = Regex.Match(Encoding.UTF8.GetString(b), @"const APP_VERSION = (\d+);");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }
    static void LoadHtml()
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("TelaCall.html"))
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            html = ms.ToArray();
        }
        servedVersion = ParseVersion(html);
        try
        {
            if (File.Exists(CachePath))
            {
                byte[] c = File.ReadAllBytes(CachePath);
                int cv = ParseVersion(c);
                // launcher 16: arquivo cortado (PC desligou gravando) não é usado; a versão de dentro do .exe abre e baixa de novo
                // launcher 29: e só roda se for a página assinada pelo dono. A assinatura fica guardada ao lado; sem ela (primeira abertura
                // depois de atualizar) ou trocada, abre a de dentro do programa, e a conferência de atualização logo abaixo baixa a certa
                if (cv > servedVersion && ValidPage(c))
                {
                    string why = Signed(File.Exists(SigPath) ? File.ReadAllText(SigPath, Encoding.UTF8) : null, "app", cv, c);
                    if (why == null) { html = c; servedVersion = cv; }
                    else Log("app.html v" + cv + " não usado: " + why);
                }
                else if (cv > servedVersion) Log("app.html incompleto (v" + cv + "): ignorado");
            }
        }
        catch (Exception e) { Log("LoadHtml: " + e.Message); }
    }
    static byte[] FetchBytes(string url, int timeoutMs, int max) // launcher 29: max = tamanho máximo aceito
    {
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
        req.UserAgent = "ProgramaCallDosLiseiro";
        req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
        using (var resp = (HttpWebResponse)req.GetResponse())
        using (var s = resp.GetResponseStream())
        using (var ms = new MemoryStream())
        {
            var b = new byte[65536]; int n;
            while ((n = s.Read(b, 0, b.Length)) > 0) { if (ms.Length + n > max) throw new IOException("arquivo grande demais: " + url.Split('?')[0]); ms.Write(b, 0, n); }
            return ms.ToArray();
        }
    }
    static int JsonInt(string json, string key)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*(\\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value) : 0;
    }
    static string JsonStr(string json, string key)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
        return m.Success ? m.Groups[1].Value : null;
    }
    static volatile bool exeReplaced;
    // 0 = nada novo, 1 = app atualizado, 2 = o .exe foi trocado (precisa reabrir)
    static int CheckUpdates()
    {
        if (Config.UpdateUrl == "") return 0;
        lock (updLock)
        {
            try
            {
                string bust = "?t=" + DateTime.UtcNow.Ticks;
                string json = Encoding.UTF8.GetString(FetchBytes(Config.UpdateUrl + "version.json" + bust, 6000, 65536));
                int ver = JsonInt(json, "version"), lver = JsonInt(json, "launcher");
                string exeName = JsonStr(json, "exe");
                // launcher 17: toda atualização precisa estar assinada com a chave do dono (que fica só no PC dele).
                // Quem invadir o GitHub ou o site consegue trocar os arquivos, mas não consegue assinar: o Concorde recusa.
                string sigs = null;
                Func<string> Sigs = () => sigs ?? (sigs = Encoding.UTF8.GetString(FetchBytes(Config.UpdateUrl + "assinatura.json" + bust, 6000, 65536)));
                // launcher 23 (C21): o .exe tem o seu próprio try. Antes, se gravar o .exe novo falhasse (antivírus, pasta só de
                // leitura), o erro pulava também a atualização do app, e o PC ficava preso na versão velha.
                if (!exeReplaced && lver > Config.LauncherVersion && exeName != null)
                try
                {
                    byte[] exe = FetchBytes(Config.UpdateUrl + Uri.EscapeDataString(exeName) + bust, 60000, 100 << 20);
                    string why = Signed(Sigs(), "exe", lver, exe);
                    if (why != null) LogOnce("exe " + lver + " recusado: " + why);
                    else if (exe.Length > 50000 && exe[0] == 'M' && exe[1] == 'Z')
                    {
                        // launcher 16: grava o novo inteiro do lado (.novo) e só então troca. Antes renomeava o atual e gravava
                        // por cima: se a gravação falhasse (antivírus, disco cheio), o Concorde.exe sumia.
                        string me = Application.ExecutablePath, old = me + ".old", novo = me + ".novo";
                        File.WriteAllBytes(novo, exe);
                        if (new FileInfo(novo).Length != exe.Length) throw new IOException("o .exe novo não gravou inteiro");
                        try { File.Delete(old); } catch { }
                        File.Move(me, old);
                        try { File.Move(novo, me); }
                        catch (Exception e) { File.Move(old, me); throw new IOException("troca do .exe desfeita: " + e.Message); }
                        Log("exe atualizado: launcher " + Config.LauncherVersion + " -> " + lver);
                        exeReplaced = true;
                        return 2;
                    }
                }
                catch (Exception e) { LogOnce("atualização do exe: " + e.Message); }
                if (ver > servedVersion)
                {
                    byte[] page = FetchBytes(Config.UpdateUrl + "index.html" + bust, 30000, 20 << 20);
                    string why = Signed(Sigs(), "app", ver, page);
                    if (why != null) { LogOnce("app v" + ver + " recusado: " + why); return 0; }
                    if (ParseVersion(page) == ver && ValidPage(page))
                    {
                        // gravado do jeito seguro (.tmp + troca): nunca fica um app.html pela metade
                        SafeWrite(SigPath, Sigs()); // launcher 29: pra conferir de novo a cada abertura
                        SafeWrite(CachePath, Encoding.UTF8.GetString(page));
                        html = page; servedVersion = ver;
                        Log("app atualizado para v" + ver);
                        return 1;
                    }
                    Log("index.html v" + ver + " veio incompleto: ignorado");
                }
            }
            catch (Exception e) { Log("atualização: " + e.Message); }
            return 0;
        }
    }

    // ---------- launcher 17: atualização assinada ----------
    // chave PÚBLICA do dono (RSA 3072). A privada fica só no PC dele (Concorde-chave\chave-privada-atualizacao.pem).
    const string UpdKeyMod = "rlF5+3+hPcrCZEkjUTo29tZXbQFn5EzQHLS3lvxSdmYX5ARnUn9YIyQGhuPMup3xQV5/QfG78jXoqxu3TSCRaMAxYLwNpnx8aowuSgJlww3AuNzalCnrzchCJPbr7WTCXOq3GlFqPP4e3EAegkc58Toi9gyJgk9ueqRq7xiW2Mw2/Tn+vA8BV9eWc9I5emTlAwe8Um1DpGaKlWm1j58RCm8SqbBYxxns5rsnlP4pZWWTDiqSA4wbuaKt38iCmgIUffvxX7d2+sHozBtDKXyqYrPBZiajKT0n3MhxCCLH/3Ewcqxrpk4y757Bs2AHwSd/sgC8Y4Vyyc/RQ72jFGpSLL9uZtQPiVyjUPPf1WrBPRKdDS6EdmS3VOlbnXioxBu4yuMpUNj4/jfsWLIiMy1ngAAL5gP2pr8vAwOmDhE0mBJ/C0NSYvj22yZ+28DNvsDk3Hng7uCiJt9DEJc4Quf2hHBUrkyJnaJrjx22jX7xlmIeRXqUWnBuqTE+KZPaO9Dn";
    // assinatura.json: {"app":{"v":40,"sha":"<sha256 hex>","sig":"<base64>"},"exe":{...}}
    // a assinatura vale para o texto "concorde-<app|exe>|<versão>|<sha256 hex>": não dá pra reaproveitar a de outra versão
    static string Signed(string sigs, string kind, int ver, byte[] file)
    {
        try
        {
            var m = Regex.Match(sigs ?? "", "\"" + kind + "\"\\s*:\\s*(\\{[^}]*\\})");
            if (!m.Success) return "sem assinatura";
            string part = m.Groups[1].Value, sha = JsonStr(part, "sha"), sig = JsonStr(part, "sig");
            if (JsonInt(part, "v") != ver) return "assinatura é de outra versão";
            string hex;
            using (var h = System.Security.Cryptography.SHA256.Create()) hex = BitConverter.ToString(h.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
            if (sha != hex) return "o arquivo não bate com o assinado";
            using (var rsa = new System.Security.Cryptography.RSACryptoServiceProvider())
            {
                rsa.ImportParameters(new System.Security.Cryptography.RSAParameters { Modulus = Convert.FromBase64String(UpdKeyMod), Exponent = new byte[] { 1, 0, 1 } });
                byte[] msg = Encoding.UTF8.GetBytes("concorde-" + kind + "|" + ver + "|" + hex);
                if (!rsa.VerifyData(msg, "SHA256", Convert.FromBase64String(sig ?? ""))) return "assinatura inválida";
            }
            return null;
        }
        catch (Exception e) { return "erro ao conferir: " + e.Message; }
    }
    static string lastLog;
    static void LogOnce(string s) { if (s != lastLog) { lastLog = s; Log(s); } }

    // launcher 16: cada pedido em paralelo. Antes era um por vez: uma prévia de link lenta (6 s) ou o download do .exe novo
    // (até 60 s) travava o backup da conta e todo o resto.
    static void Serve(HttpListener listener)
    {
        while (listener.IsListening)
        {
            HttpListenerContext c;
            // launcher 23 (C20): um erro passageiro não encerra mais o atendimento (antes o programa seguia aberto, mas cópia
            // da conta, atualização, captura e som paravam sem registro). Só sai quando o servidor foi parado de verdade.
            try { c = listener.GetContext(); }
            catch (Exception e) { if (!listener.IsListening) return; LogOnce("servidor: " + e.Message); Thread.Sleep(200); continue; }
            ThreadPool.QueueUserWorkItem(_ => Handle(c));
        }
    }
    static readonly object backupLock = new object();
    static void Handle(HttpListenerContext c)
    {
            try
            {
                // launcher 23 (auditoria v51, C2): só atende pedidos do PRÓPRIO PC. O Windows escuta essa porta em todas as placas
                // de rede: com Host "localhost", outro PC da casa (ou de uma VPN de jogo) recebia a página e, sem o firewall, a
                // conta e a captura. O app (Edge aberto pelo programa) e o site chegam sempre pelo próprio PC.
                if (!c.Request.IsLocal) { c.Response.StatusCode = 403; c.Response.Close(); return; }
                string path = c.Request.Url.AbsolutePath;
                // launcher 29: ver Autorizado. A exceção é o convite entregue por outro Concorde.exe (aberto pelo link), que manda a chave gravada na pasta de dados
                if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && !(path == "/api/convite" && c.Request.HttpMethod == "POST" && c.Request.Headers["X-Chave"] == chaveConvite) && !Autorizado(c.Request))
                { LogOnce("pedido recusado: não veio do app (" + path + ")"); c.Response.StatusCode = 403; c.Response.Close(); return; }
                if (path == "/" && c.Request.QueryString["s"] != null)
                {
                    // launcher 29: a janela que o programa abriu: troca a chave do endereço pelo cookie e tira ela da barra
                    if (EntradaVale(c.Request.QueryString["s"])) PoeBiscoito(c);
                    c.Response.Headers["Cache-Control"] = "no-store"; c.Response.StatusCode = 302; c.Response.Headers["Location"] = "/";
                }
                else if (path == "/" || path == "/index.html")
                {
                    if (DoApp(DonoDaConexao(c.Request))) PoeBiscoito(c); // launcher 29
                    byte[] page = html;
                    c.Response.ContentType = "text/html; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    // launcher 23 (C42): outro site não consegue pôr o Concorde dentro de um quadro (iframe) pra induzir cliques
                    c.Response.Headers["X-Frame-Options"] = "DENY";
                    c.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
                    c.Response.OutputStream.Write(page, 0, page.Length);
                }
                else if (path == "/api/update" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // o app pergunta de tempos em tempos: baixa a versão nova se tiver
                    int r = c.Request.HttpMethod == "POST" ? CheckUpdates() : 0;
                    byte[] body = Encoding.UTF8.GetBytes("{\"app\":" + servedVersion + ",\"launcher\":" + Config.LauncherVersion +
                        ",\"restart\":" + (exeReplaced ? "true" : "false") + ",\"enabled\":" + (Config.UpdateUrl != "" ? "true" : "false") +
                        ",\"url\":\"" + Config.UpdateUrl.Replace("\\", "").Replace("\"", "") + "\"}");
                    c.Response.ContentType = "application/json";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/apps" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // programas abertos, pra escolher de qual vai o som da transmissão
                    var sb = new StringBuilder("{\"supported\":" + (AppAudio.Supported ? "true" : "false") + ",\"apps\":[");
                    bool first = true;
                    foreach (var a in AppAudio.ListApps(Process.GetCurrentProcess().Id, DataDir))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append("{\"pid\":" + a.Pid + ",\"name\":" + JsonEsc(a.Name) + ",\"title\":" + JsonEsc(a.Title) + "}");
                    }
                    byte[] body = Encoding.UTF8.GetBytes(sb.Append("]}").ToString());
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/appaudio" && c.Request.IsWebSocketRequest && c.Request.Headers["Origin"] == "http://localhost:" + Port)
                {
                    // o som do programa escolhido vai pro app por WebSocket (só a página do próprio Concorde pode abrir)
                    int pid; if (!int.TryParse(c.Request.QueryString["pid"], out pid) || pid < 0) { c.Response.StatusCode = 400; c.Response.Close(); return; }
                    var ctx = c;
                    var t = new Thread(() => StreamAppAudio(ctx, pid));
                    t.IsBackground = true;
                    t.SetApartmentState(ApartmentState.MTA);
                    t.Start();
                    return; // a conexão fica aberta
                }
                else if (path == "/api/capture/sources" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 21: telas e janelas que dá pra transmitir pela captura própria (60 fps, sem a trava do navegador)
                    byte[] body = Encoding.UTF8.GetBytes(ScreenCapture.SourcesJson(Process.GetCurrentProcess().Id, DataDir));
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/capture" && c.Request.IsWebSocketRequest && c.Request.Headers["Origin"] == "http://localhost:" + Port)
                {
                    // launcher 21: os quadros da tela/janela escolhida vão pro app por WebSocket (só a página do próprio Concorde pode abrir)
                    var ctx = c;
                    var t = new Thread(() => ScreenCapture.Serve(ctx));
                    t.IsBackground = true;
                    t.SetApartmentState(ApartmentState.MTA);
                    t.Start();
                    return; // a conexão fica aberta
                }
                else if (path == "/api/backup" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // cópia de segurança da conta (fora do navegador): se o navegador perder os dados, o app restaura daqui
                    string file = Path.Combine(DataRoot, "conta.json");
                    // segunda cópia em Documentos\Concorde (no OneDrive vai pra nuvem: formatou o PC, a conta continua salva)
                    string cloud = Path.Combine(CloudDir, "conta.json");
                    // e cada conta que já entrou neste PC fica em contas\<usuário>.json (pra sair e entrar de novo, ou trocar de conta)
                    string user = AccountUser(c.Request.QueryString["user"]);
                    byte[] body;
                    if (c.Request.HttpMethod == "POST")
                    {
                        string json = LeCorpo(c.Request, 120 << 20); // launcher 29: 40 milhões de letras cabem com folga
                        if (json == null) { Log("backup grande demais: recusado"); c.Response.StatusCode = 413; c.Response.Close(); return; }
                        if (c.Request.QueryString["nuvem"] == "1")
                        {
                            // a cópia do OneDrive, já criptografada com a senha pelo app
                            if (user != null && json.Length < 40000000 && IsEnvelope(json) && json.TrimEnd().EndsWith("}") && IsAccountOf(json, user))
                            {
                                bool now = c.Request.QueryString["agora"] == "1", gravou = false;
                                lock (backupLock)
                                {
                                    try
                                    {
                                        string cu = Path.Combine(CloudDir, @"contas\" + user + ".json");
                                        if (now || !File.Exists(cu) || !IsEnvelope(File.ReadAllText(cu, Encoding.UTF8)) || (DateTime.Now - File.GetLastWriteTime(cu)).TotalMinutes >= 10)
                                        {
                                            SafeWrite(cu, json);
                                            // a conta.json da nuvem: só se for desta conta (ou não existir / for antiga sem proteção)
                                            if (!File.Exists(cloud) || IsAccountOf(ReadAcc(cloud), user) || !IsEnvelope(File.ReadAllText(cloud, Encoding.UTF8))) SafeWrite(cloud, json);
                                            gravou = true;
                                        }
                                    }
                                    catch (Exception e) { Log("cópia do OneDrive falhou: " + e.Message); }
                                }
                                body = Encoding.UTF8.GetBytes("{\"ok\":true,\"gravou\":" + (gravou ? "true" : "false") + "}"); // launcher 24: pulou (menos de 10 min)? o app manda de novo depois
                            }
                            else body = Encoding.UTF8.GetBytes("{\"ok\":false}");
                        }
                        else if (json.Length > 20 && json.Length < 30000000 && json.StartsWith("{") && json.TrimEnd().EndsWith("}") && json.Contains("\"tc-me\"") && CodeOf(json) != null)
                        {
                            bool now = c.Request.QueryString["agora"] == "1";
                            lock (backupLock)
                            if (c.Request.QueryString["guardar"] == "1")
                            {
                                // antes de voltar pra uma cópia antiga: a de agora fica em guardadas\ (dá pra desfazer)
                                WriteLocal(Path.Combine(DataRoot, "guardadas", "conta-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json"), json);
                                body = Encoding.UTF8.GetBytes("{\"ok\":true}");
                            }
                            else
                            {
                                Directory.CreateDirectory(DataRoot);
                                string why = c.Request.QueryString["restaurou"] == "1" ? null : ShrinkCheck(file, json);
                                if (why != null)
                                {
                                    // launcher 16: a cópia nova é bem menor que a guardada (o navegador pode ter "esquecido" amigos e
                                    // mensagens): não grava por cima. Se continuar assim por 1 h, aceita, mas guarda a grande antes.
                                    Log("backup segurado: " + why);
                                    body = Encoding.UTF8.GetBytes("{\"ok\":false,\"motivo\":\"encolheu\"}");
                                }
                                else
                                {
                                    Generation(file);
                                    if (File.Exists(file)) { try { File.Copy(file, Path.Combine(DataRoot, "conta.anterior.json"), true); } catch { } }
                                    WriteLocal(file, json);
                                    if (user != null) WriteLocal(Path.Combine(DataRoot, @"contas\" + user + ".json"), json);
                                    DailyCopy(json, user);
                                    // a da nuvem é atualizada no máximo a cada 10 min (pra não ficar sincronizando o tempo todo); ao sair, na hora
                                    try
                                    {
                                        // launcher 18: conta com senha NÃO vai mais em texto puro pro OneDrive (o app manda a versão
                                        // criptografada com ?nuvem=1). Só conta sem senha continua indo como antes.
                                        if (!json.Contains("\"tc-vkey\"") && (now || !File.Exists(cloud) || (DateTime.Now - File.GetLastWriteTime(cloud)).TotalMinutes >= 10))
                                        {
                                            SafeWrite(cloud, json);
                                            if (user != null) SafeWrite(Path.Combine(CloudDir, @"contas\" + user + ".json"), json);
                                        }
                                    }
                                    catch (Exception e) { Log("cópia do OneDrive falhou: " + e.Message); }
                                    body = Encoding.UTF8.GetBytes("{\"ok\":true}");
                                }
                            }
                        }
                        else body = Encoding.UTF8.GetBytes("{\"ok\":false}");
                    }
                    else if (c.Request.HttpMethod == "DELETE")
                    {
                        // saiu da conta: não entra mais sozinho nela (a cópia em contas\ continua)
                        // só apaga se a cópia for mesmo da conta que saiu (outra conta ou perfil de teste não apaga a de ninguém)
                        lock (backupLock)
                            foreach (var f in new[] { file, cloud }) try { if (File.Exists(f) && user != null && IsAccountOf(ReadAcc(f), user)) File.Delete(f); } catch { }
                        body = Encoding.UTF8.GetBytes("{\"ok\":true}");
                    }
                    else
                    {
                        string src;
                        if (user != null) src = Newest(Path.Combine(DataRoot, @"contas\" + user + ".json"), Path.Combine(CloudDir, @"contas\" + user + ".json"));
                        else src = File.Exists(file) ? file : File.Exists(cloud) ? cloud : null; // a cópia do PC; se não tiver (PC formatado), a da nuvem
                        lock (backupLock)
                        {
                            try { body = src != null ? Encoding.UTF8.GetBytes(ReadAcc(src)) : Encoding.UTF8.GetBytes("{}"); }
                            catch { body = Encoding.UTF8.GetBytes("{}"); }
                        }
                    }
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/historico" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 16: cópias antigas da conta (uma por dia, as de meia em meia hora e as grandes guardadas),
                    // pra recuperar amigos e mensagens que sumiram. Sem "f": a lista; com "f=pasta/arquivo.json": o conteúdo.
                    string f = c.Request.QueryString["f"];
                    byte[] body;
                    if (f == null)
                    {
                        var sb = new StringBuilder("[");
                        foreach (var dir in HistDirs)
                        {
                            string d = Path.Combine(DataRoot, dir);
                            if (!Directory.Exists(d)) continue;
                            foreach (var p in Directory.GetFiles(d, "*.json"))
                            {
                                var fi = new FileInfo(p);
                                long t = (long)(fi.LastWriteTimeUtc - new DateTime(1970, 1, 1)).TotalMilliseconds;
                                if (sb.Length > 1) sb.Append(',');
                                sb.Append("{\"f\":" + JsonEsc(dir + "/" + fi.Name) + ",\"t\":" + t + ",\"size\":" + fi.Length + "}");
                            }
                        }
                        body = Encoding.UTF8.GetBytes(sb.Append(']').ToString());
                    }
                    else
                    {
                        // só as pastas do histórico e só nome de arquivo simples (nada de "..\")
                        var m = Regex.Match(f, @"^(historico|geracoes|guardadas)/([\w.-]+\.json)$");
                        string p = m.Success ? Path.Combine(DataRoot, m.Groups[1].Value, m.Groups[2].Value) : null;
                        lock (backupLock) body = p != null && File.Exists(p) ? Encoding.UTF8.GetBytes(ReadAcc(p)) : Encoding.UTF8.GetBytes("{}");
                    }
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/accounts" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // contas guardadas neste PC e no OneDrive: [{"user":"x","t":ms}]
                    var seen = new System.Collections.Generic.Dictionary<string, long>();
                    foreach (var dir in new[] { Path.Combine(DataRoot, "contas"), Path.Combine(CloudDir, "contas") })
                    {
                        try
                        {
                            if (!Directory.Exists(dir)) continue;
                            foreach (var f in Directory.GetFiles(dir, "*.json"))
                            {
                                string u = AccountUser(Path.GetFileNameWithoutExtension(f));
                                if (u == null) continue;
                                long t = (long)(File.GetLastWriteTimeUtc(f) - new DateTime(1970, 1, 1)).TotalMilliseconds;
                                long old; if (!seen.TryGetValue(u, out old) || t > old) seen[u] = t;
                            }
                        }
                        catch { }
                    }
                    var sb = new StringBuilder("[");
                    foreach (var kv in seen) { if (sb.Length > 1) sb.Append(','); sb.Append("{\"user\":\"" + kv.Key + "\",\"t\":" + kv.Value + "}"); }
                    byte[] body = Encoding.UTF8.GetBytes(sb.Append(']').ToString());
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/activity" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // jogo aberto agora (pra mostrar "Jogando ..." igual Discord)
                    var g = Activity.CurrentGame();
                    string json = g == null ? "{\"game\":null}"
                        : "{\"game\":" + JsonEsc(g.Name) + ",\"since\":" + g.Since + ",\"store\":" + JsonEsc(g.Store) + "}";
                    byte[] body = Encoding.UTF8.GetBytes(json);
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/games" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // busca de jogos na loja da Steam (pra "Jogos que eu gosto" e "Lista de desejos")
                    string gid = c.Request.QueryString["img"];
                    byte[] body = Encoding.UTF8.GetBytes(gid != null ? Activity.GameImage(gid) : Activity.SearchGames(Arg(c, "q")));
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/preview" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // prévia de link (título, descrição, imagem), igual os cartões do Discord
                    byte[] body = Encoding.UTF8.GetBytes(Activity.Preview(Arg(c, "url")));
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/live" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 19: o app avisa "estou transmitindo a tela" (repete a cada 10 s) ou "parei".
                    // Se o app travar e parar de avisar, em 30 s a prioridade volta ao normal sozinha.
                    if (c.Request.HttpMethod == "POST")
                        Interlocked.Exchange(ref liveUntilTicks, c.Request.QueryString["on"] == "1" ? DateTime.UtcNow.AddSeconds(30).Ticks : 0);
                    int n; lock (boosted) n = boosted.Count;
                    byte[] body = Encoding.UTF8.GetBytes("{\"live\":" + (LiveOn() ? "true" : "false") + ",\"boosted\":" + n + "}");
                    c.Response.ContentType = "application/json";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/flash" && c.Request.Headers["X-TelaCall"] == "1" && c.Request.HttpMethod == "POST")
                {
                    // launcher 20 (D2): chegou mensagem direta, menção ou chamada com o Concorde atrás de outra janela:
                    // o botão dele na barra de tarefas pisca, igual o Discord. A página sozinha não consegue fazer isso.
                    ThreadPool.QueueUserWorkItem(_ => FlashApp());
                    c.Response.StatusCode = 204;
                }
                else if (path == "/api/registro" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 25: POST = linhas pra gravar (ou abrir=1: mostra a pasta); GET = o final, pro "Copiar registro"
                    if (c.Request.HttpMethod == "POST")
                    {
                        if (c.Request.QueryString["abrir"] == "1") { Directory.CreateDirectory(RegDir); Process.Start("explorer.exe", "\"" + RegDir + "\""); }
                        else
                        {
                            if (c.Request.ContentLength64 <= 0 || c.Request.ContentLength64 > 512 * 1024) { c.Response.StatusCode = 400; c.Response.Close(); return; }
                            string linhas = LeCorpo(c.Request, 512 * 1024); if (linhas != null) Registro(linhas.Split('\n'));
                        }
                        c.Response.StatusCode = 204;
                    }
                    else
                    {
                        byte[] body = Encoding.UTF8.GetBytes(RegistroFim());
                        c.Response.ContentType = "text/plain; charset=utf-8";
                        c.Response.Headers["Cache-Control"] = "no-store";
                        c.Response.OutputStream.Write(body, 0, body.Length);
                    }
                }
                else if (path == "/api/convite" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 25: POST = outro Concorde.exe, aberto pelo link, entrega o convite; GET = a página do app busca
                    string resp;
                    if (c.Request.HttpMethod == "POST")
                    {
                        string s = null;
                        if (c.Request.ContentLength64 > 0 && c.Request.ContentLength64 < 1700) using (var r = new StreamReader(c.Request.InputStream, Encoding.ASCII)) s = r.ReadToEnd();
                        if (!GuardaConvite(s)) { c.Response.StatusCode = 400; c.Response.Close(); return; }
                        resp = "{\"ok\":true}";
                    }
                    else resp = ConviteJson();
                    byte[] body = Encoding.UTF8.GetBytes(resp);
                    c.Response.ContentType = "application/json";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/direto" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 24: porta e senha da conexão direta da live (ver a classe Direto, no ScreenCapture.cs)
                    byte[] body = Encoding.UTF8.GetBytes(Direto.Json());
                    c.Response.ContentType = "application/json";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/gpu" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // launcher 24: placa de vídeo do app. GET = como está; POST = a escolha da pessoa (modo) ou o resultado do teste (prova)
                    if (c.Request.HttpMethod == "POST") GpuMuda(c.Request.QueryString["modo"], c.Request.QueryString["prova"], Arg(c, "motivo"));
                    byte[] body = Encoding.UTF8.GetBytes(GpuJson());
                    c.Response.ContentType = "application/json; charset=utf-8";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else if (path == "/api/autostart" && c.Request.Headers["X-TelaCall"] == "1")
                {
                    // o cabeçalho próprio impede outros sites de mexerem nisso
                    if (c.Request.HttpMethod == "POST") SetAutostart(c.Request.QueryString["on"] == "1");
                    byte[] body = Encoding.UTF8.GetBytes("{\"enabled\":" + (AutostartEnabled() ? "true" : "false") + "}");
                    c.Response.ContentType = "application/json";
                    c.Response.Headers["Cache-Control"] = "no-store";
                    c.Response.OutputStream.Write(body, 0, body.Length);
                }
                else c.Response.StatusCode = 404;
                c.Response.Close();
            }
            catch (Exception e) { Log("erro em " + c.Request.Url.AbsolutePath + ": " + e.Message); try { c.Response.Abort(); } catch { } }
    }

    // "Desinstalar" (pelo Windows → Aplicativos instalados): tira o programa, os atalhos e o "abrir com o Windows".
    // Amigos e mensagens (AppData\Local\TelaCall) ficam, caso instale de novo.
    static void Uninstall(bool quiet)
    {
        if (!quiet && MessageBox.Show("Desinstalar o CROCOLISO deste PC?\n\nSeus amigos e mensagens ficam guardados caso você instale de novo.",
                AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        // fecha a janela com calma (igual o X) pra não perder dados; força só se não fechar
        var browsers = new System.Collections.Generic.List<Process>();
        try
        {
            using (var q = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='msedge.exe' OR Name='chrome.exe'"))
            foreach (ManagementObject p in q.Get())
            {
                var cmd = p["CommandLine"] as string;
                if (cmd != null && cmd.IndexOf(DataDir, StringComparison.OrdinalIgnoreCase) >= 0) try { browsers.Add(Process.GetProcessById((int)(uint)p["ProcessId"])); } catch { }
            }
        }
        catch { }
        foreach (var b in browsers) try { if (b.MainWindowHandle != IntPtr.Zero) b.CloseMainWindow(); } catch { }
        // launcher 16: espera e pergunta em vez de fechar o navegador à força (a força pode apagar os dados)
        Func<bool> open = () => browsers.Exists(b => { try { return !b.HasExited; } catch { return false; } });
        while (true)
        {
            var until = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < until && open()) Thread.Sleep(250);
            if (!open()) break;
            if (quiet) { Log("desinstalar: janela não fechou, cancelado"); return; }
            if (MessageBox.Show("A janela do CROCOLISO ainda está aberta.\n\nFeche ela e clique em Tentar novamente.",
                    AppName, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning) != DialogResult.Retry) return;
            foreach (var b in browsers) try { if (!b.HasExited && b.MainWindowHandle != IntPtr.Zero) b.CloseMainWindow(); } catch { }
        }
        foreach (var p in Process.GetProcessesByName("Concorde")) { if (p.Id != Process.GetCurrentProcess().Id) try { p.Kill(); } catch { } }
        SetAutostart(false);
        EsqueceLink(); // launcher 25
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Concorde", false); } catch { }
        foreach (var pasta in Setup.PastasDeAtalho) foreach (var n in new[] { "CROCOLISO.lnk", "Concroliso.lnk", "Controliso.lnk", "Concorde.lnk" }) // launcher 26: nome novo e o antigo
            try { File.Delete(Path.Combine(pasta, n)); } catch { }
        if (!quiet) MessageBox.Show("O CROCOLISO foi desinstalado.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        // o .exe em uso não se apaga sozinho: pede pro Windows apagar a pasta logo depois que este programa fechar
        string dir = Path.GetDirectoryName(Application.ExecutablePath);
        if (dir.EndsWith(@"\Programs\Concorde", StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo("cmd.exe", "/c timeout /t 2 /nobreak >nul & rmdir /s /q \"" + dir + "\"");
            psi.CreateNoWindow = true; psi.UseShellExecute = false; psi.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(psi);
        }
    }

    static string JsonEsc(string s)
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

    // manda o som do programa (float estéreo 48 kHz) até o app fechar a conexão
    static void StreamAppAudio(HttpListenerContext c, int pid)
    {
        System.Net.WebSockets.WebSocket ws;
        try { ws = c.AcceptWebSocketAsync(null).Result.WebSocket; } catch { return; }
        StreamAppAudio(ws, pid);
    }
    internal static void StreamAppAudio(System.Net.WebSockets.WebSocket ws, int pid) // launcher 24: pela conexão do Windows ou pela direta
    {
        var stop = new ManualResetEvent(false);
        var rx = new Thread(() =>
        {
            var b = new byte[256];
            try
            {
                while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    var r = ws.ReceiveAsync(new ArraySegment<byte>(b), CancellationToken.None).Result;
                    if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                }
            }
            catch { }
            stop.Set();
        });
        rx.IsBackground = true;
        rx.Start();
        Action<float[], int> send = (buf, n) =>
        {
            var bytes = new byte[n * 4];
            Buffer.BlockCopy(buf, 0, bytes, 0, n * 4);
            try { ws.SendAsync(new ArraySegment<byte>(bytes), System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None).Wait(); }
            catch { stop.Set(); }
        };
        // pid 0 = "som do PC inteiro" sem o Discord e sem as vozes da call
        Aviso.Muda(1); string err; // launcher 29
        try { err = pid == 0 ? AppAudio.CapturePc(Process.GetCurrentProcess().Id, DataDir, send, stop) : AppAudio.Capture(pid, send, stop); }
        finally { Aviso.Muda(-1); }
        try
        {
            if (err != null)
            {
                var e = Encoding.UTF8.GetBytes("erro:" + err);
                ws.SendAsync(new ArraySegment<byte>(e), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None).Wait(1000);
            }
            ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).Wait(1000);
        }
        catch { }
    }

    static bool AutostartEnabled()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                if (k == null) return false;
                if (k.GetValue(RunName) != null) return true;
                foreach (var n in OldRunNames) if (k.GetValue(n) != null) return true;
                return false;
            }
        }
        catch { return false; }
    }

    static void SetAutostart(bool on)
    {
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --startup");
                else k.DeleteValue(RunName, false);
                foreach (var n in OldRunNames) k.DeleteValue(n, false); // troca o nome antigo pelo novo

            }
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    delegate bool EnumWindowsProc(IntPtr h, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);

    // a barrinha do Edge "http://localhost:47821 está compartilhando sua tela. [Parar] [Ocultar]": esconde sozinho,
    // igual clicar em "Ocultar" (pra parar a live tem o botão no próprio Concorde). Só a barra do Concorde, pelo endereço no título;
    // avisos do tipo "localhost:47821 diz" não têm "compartilh" no título e ficam como estão.
    static void HideShareBar()
    {
        string origin = "localhost:" + Port;
        var t = new StringBuilder(300); var c = new StringBuilder(64);
        while (true)
        {
            Thread.Sleep(700);
            try
            {
                EnumWindows((h, l) =>
                {
                    if (!IsWindowVisible(h)) return true;
                    c.Clear(); GetClassName(h, c, 64);
                    if (c.ToString() != "Chrome_WidgetWin_1") return true;
                    t.Clear(); GetWindowText(h, t, 300);
                    string s = t.ToString();
                    if (s.IndexOf(origin, StringComparison.OrdinalIgnoreCase) >= 0 &&
                        (s.IndexOf("compartilh", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("sharing", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        uint pid; GetWindowThreadProcessId(h, out pid);
                        if (DoApp((int)pid)) ShowWindow(h, 0); // 0 = esconder. launcher 29: só janela do próprio app
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }
    }

    // acha a janela pelo processo do navegador do app (o título muda enquanto carrega)
    static void MinimizeWhenReady(string dataDir)
    {
        for (int i = 0; i < 60; i++)
        {
            Thread.Sleep(500);
            IntPtr found = JanelaDoApp(dataDir);
            if (found != IntPtr.Zero) { Thread.Sleep(800); ShowWindow(found, 6); return; } // 6 = minimizar
        }
    }
    static IntPtr JanelaDoApp(string dataDir)
    {
        var pids = new System.Collections.Generic.HashSet<uint>();
        try
        {
            using (var q = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='msedge.exe' OR Name='chrome.exe'"))
            foreach (ManagementObject p in q.Get())
            {
                var cmd = p["CommandLine"] as string;
                if (cmd != null && cmd.IndexOf(dataDir, StringComparison.OrdinalIgnoreCase) >= 0) pids.Add((uint)p["ProcessId"]);
            }
        }
        catch { }
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true; // 4 = tem dono (popup)
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pids.Contains(pid)) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    static string FindBrowser()
    {
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = {
            Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
        };
        foreach (var c in candidates) if (File.Exists(c)) return c;
        return null;
    }

    // ---------- launcher 19 (L1): live lisa com o jogo em primeiro plano ----------
    // Enquanto você transmite a tela, o app avisa em /api/live. Aqui a prioridade dos processos do Edge do Concorde
    // sobe pra "Acima do normal": com o processador no talo (jogo pesado), o Windows atende a live antes do resto.
    // Medido em 18/12/2026 com todos os núcleos ocupados: a live saiu de ~26 fps pra ~56 fps. Parou a live: volta ao normal.
    static long liveUntilTicks; // até quando a live vale (relógio UTC em ticks); 0 = sem live
    static readonly System.Collections.Generic.HashSet<int> boosted = new System.Collections.Generic.HashSet<int>(); // processos que ESTE launcher subiu
    static bool LiveOn() { return DateTime.UtcNow.Ticks < Interlocked.Read(ref liveUntilTicks); }
    static void LivePriorityLoop()
    {
        DateTime lastScan = DateTime.MinValue;
        while (true)
        {
            Thread.Sleep(1000);
            try
            {
                if (LiveOn())
                {
                    // na hora que a live começa e depois de 10 em 10 s: o Edge pode abrir processos novos no meio da live
                    if ((DateTime.UtcNow - lastScan).TotalSeconds < 10) continue;
                    RegistraPc(lastScan == DateTime.MinValue); // launcher 25
                    lastScan = DateTime.UtcNow;
                    foreach (int pid in BrowserPids(DataDir))
                    {
                        try
                        {
                            using (var p = Process.GetProcessById(pid))
                            {
                                // só mexe em quem está no "Normal": o processo de vídeo do Edge já nasce "Acima do normal" e fica como está
                                if (p.PriorityClass != ProcessPriorityClass.Normal) continue;
                                p.PriorityClass = ProcessPriorityClass.AboveNormal;
                                lock (boosted) boosted.Add(pid);
                            }
                        }
                        catch { } // o processo fechou no meio
                    }
                }
                else
                {
                    lastScan = DateTime.MinValue;
                    int[] pids;
                    lock (boosted) { pids = new int[boosted.Count]; boosted.CopyTo(pids); boosted.Clear(); }
                    if (pids.Length == 0) continue;
                    // devolve só o que este launcher subiu, e só se o processo ainda for do Concorde (o Windows reaproveita números)
                    var mine = new System.Collections.Generic.HashSet<int>(BrowserPids(DataDir));
                    foreach (int pid in pids)
                    {
                        if (!mine.Contains(pid)) continue;
                        try { using (var p = Process.GetProcessById(pid)) if (p.PriorityClass == ProcessPriorityClass.AboveNormal) p.PriorityClass = ProcessPriorityClass.Normal; }
                        catch { }
                    }
                }
            }
            catch (Exception e) { LogOnce("prioridade da live: " + e.Message); }
        }
    }
    // ---------- launcher 20 (D2): piscar na barra de tarefas ----------
    // Pisca 3 vezes o botão da janela do Concorde e o Windows deixa ele aceso (laranja) até você abrir a janela.
    // Só a janela principal do Edge do Concorde (sem dono, com título); a barrinha "está compartilhando" fica de fora.
    [StructLayout(LayoutKind.Sequential)] struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO fi);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    static long lastFlashTicks;
    static void FlashApp()
    {
        try
        {
            long now = DateTime.UtcNow.Ticks;
            if (now - Interlocked.Read(ref lastFlashTicks) < TimeSpan.FromSeconds(2).Ticks) return; // no máximo 1 vez a cada 2 s
            Interlocked.Exchange(ref lastFlashTicks, now);
            var pids = new System.Collections.Generic.HashSet<int>(BrowserPids(DataDir));
            if (pids.Count == 0) return;
            IntPtr front = GetForegroundWindow();
            var cls = new StringBuilder(64); var title = new StringBuilder(300); int n = 0;
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true; // 4 = tem dono (popup)
                uint pid; GetWindowThreadProcessId(h, out pid);
                if (!pids.Contains((int)pid)) return true;
                cls.Clear(); GetClassName(h, cls, 64);
                if (cls.ToString() != "Chrome_WidgetWin_1") return true;
                title.Clear(); GetWindowText(h, title, 300);
                string t = title.ToString();
                if (t.Length == 0 || t.IndexOf("compartilh", StringComparison.OrdinalIgnoreCase) >= 0 || t.IndexOf("sharing", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (h == front) return true; // já está na frente: não precisa piscar
                var fi = new FLASHWINFO { hwnd = h, dwFlags = 2 /* FLASHW_TRAY: só o botão da barra */, uCount = 3, dwTimeout = 0 };
                fi.cbSize = (uint)Marshal.SizeOf(fi);
                FlashWindowEx(ref fi); n++;
                return true;
            }, IntPtr.Zero);
            LogOnce("piscar: " + n + " janela(s)"); // anota só quando muda (0 = não achou a janela)
        }
        catch (Exception e) { LogOnce("piscar: " + e.Message); }
    }

    // números (PIDs) dos processos do navegador do app: todos levam a pasta de dados do Concorde na linha de comando
    static System.Collections.Generic.List<int> BrowserPids(string dataDir)
    {
        var list = new System.Collections.Generic.List<int>();
        try
        {
            using (var q = new ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='msedge.exe' OR Name='chrome.exe'"))
            foreach (ManagementObject p in q.Get())
            {
                var cmd = p["CommandLine"] as string;
                if (cmd != null && cmd.IndexOf(dataDir, StringComparison.OrdinalIgnoreCase) >= 0) list.Add((int)(uint)p["ProcessId"]);
            }
        }
        catch { }
        return list;
    }

    static bool BrowserRunning(string dataDir)
    {
        try
        {
            using (var q = new ManagementObjectSearcher("SELECT CommandLine, HandleCount FROM Win32_Process WHERE Name='msedge.exe' OR Name='chrome.exe'"))
            foreach (ManagementObject p in q.Get())
            {
                var cmd = p["CommandLine"] as string;
                // launcher 29: o auxiliar de relatório de falhas do Edge às vezes sobra depois que a janela fecha: o programa ficava aberto sem janela, e
                // clicar no ícone só dizia "já está aberto"
                if (cmd != null && cmd.IndexOf(dataDir, StringComparison.OrdinalIgnoreCase) >= 0 && cmd.IndexOf("--type=crashpad-handler", StringComparison.Ordinal) < 0
                    && Convert.ToInt32(p["HandleCount"]) > 0) return true; // sem nenhum recurso aberto = já terminou e o Windows ainda não tirou da lista
            }
            return false;
        }
        catch { return true; }
    }
}
