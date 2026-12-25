# Gera o ícone e compila o Concorde.exe (usa só o que já vem no Windows)
# -Stage exe: só compila o Concorde.exe (o build automático do GitHub assina ele depois)
# -Stage site: não compila, só monta a pasta site com o Concorde.exe que já está lá (assinado)
param([string]$Stage = '')
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$root = Split-Path $src
Add-Type -AssemblyName System.Drawing

# ícone: o crocodilo do CROCOLISO (branco), num quadrado verde arredondado
$size = 256
$bmp = New-Object System.Drawing.Bitmap $size, $size
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$g.Clear([System.Drawing.Color]::Transparent)
function RoundRect($x, $y, $w, $h, $r) {
  $p = New-Object System.Drawing.Drawing2D.GraphicsPath
  $p.AddArc($x, $y, $r, $r, 180, 90); $p.AddArc($x + $w - $r, $y, $r, $r, 270, 90)
  $p.AddArc($x + $w - $r, $y + $h - $r, $r, $r, 0, 90); $p.AddArc($x, $y + $h - $r, $r, $r, 90, 90)
  $p.CloseFigure(); return $p
}
$grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($size, $size)),
  ([System.Drawing.Color]::FromArgb(60, 196, 107)), ([System.Drawing.Color]::FromArgb(20, 120, 63))
$g.FillPath($grad, (RoundRect 8 8 240 240 80))
# launcher 26: o desenho vem do próprio TelaCall.html (<path id="croco">): só comandos M, L, C e Z, com números absolutos
$html = [System.IO.File]::ReadAllText("$root\TelaCall.html", [System.Text.Encoding]::UTF8)
$achado = [regex]::Match($html, '<path id="croco"[^>]* d="([^"]+)"')
if (-not $achado.Success) { throw 'não achei o desenho do crocodilo no TelaCall.html' }
$plane = New-Object System.Drawing.Drawing2D.GraphicsPath   # preenchimento alternado: o olho fica vazado
$inv = [System.Globalization.CultureInfo]::InvariantCulture; $cx = 0; $cy = 0
foreach ($cmd in [regex]::Matches($achado.Groups[1].Value, '([MLCZ])([^MLCZ]*)')) {
  $n = @($cmd.Groups[2].Value.Split(',') | Where-Object { $_ -ne '' } | ForEach-Object { [single]::Parse($_, $inv) })
  switch ($cmd.Groups[1].Value) {
    'M' { $plane.StartFigure(); $cx = $n[0]; $cy = $n[1] }
    'L' { for ($k = 0; $k -lt $n.Count; $k += 2) { $plane.AddLine([single]$cx, [single]$cy, $n[$k], $n[$k + 1]); $cx = $n[$k]; $cy = $n[$k + 1] } }
    'C' { for ($k = 0; $k -lt $n.Count; $k += 6) { $plane.AddBezier([single]$cx, [single]$cy, $n[$k], $n[$k + 1], $n[$k + 2], $n[$k + 3], $n[$k + 4], $n[$k + 5]); $cx = $n[$k + 4]; $cy = $n[$k + 5] } }
    'Z' { $plane.CloseFigure() }
  }
}
$m = New-Object System.Drawing.Drawing2D.Matrix
$m.Translate(128, 128); $m.Scale(1.95, 1.95); $m.Translate(-51, -51)
$plane.Transform($m)
$g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)), $plane)
$g.Dispose()
$ms = New-Object System.IO.MemoryStream
$bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
$png = $ms.ToArray()

# ICO com PNG embutido
$ico = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $ico
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]1)
$w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0); $w.Write([byte]0)
$w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$png.Length); $w.Write([UInt32]22)
$w.Write($png); $w.Flush()
[System.IO.File]::WriteAllBytes("$src\TelaCall.ico", $ico.ToArray())

# Atualização automática:
# - versão do app: "const APP_VERSION = N;" no TelaCall.html (aumente a cada atualização)
# - versão do .exe: $LauncherVersion abaixo (aumente só quando mudar o Launcher.cs)
# - endereço de onde os apps buscam a versão nova: fonte\update-url.txt (o link do GitHub Pages)
$LauncherVersion = 29   # launcher 29 (v60): segurança (só o app fala com o programa, página conferida ao abrir, prévia de links, aviso de captura)
$html = [System.IO.File]::ReadAllText("$root\TelaCall.html")
if ($html -notmatch 'const APP_VERSION = (\d+);') { throw "TelaCall.html sem APP_VERSION" }
$appVersion = [int]$Matches[1]
$updateUrl = ''
if (Test-Path "$src\update-url.txt") { $updateUrl = (Get-Content "$src\update-url.txt" -Raw).Trim() }
if ($updateUrl -and -not $updateUrl.EndsWith('/')) { $updateUrl += '/' }
if ($updateUrl -and $updateUrl -notmatch '^https://') { throw "update-url.txt precisa começar com https://" }
$config = @"
// gerado pelo build.ps1
static class Config
{
    public const string UpdateUrl = "$updateUrl";
    public const int LauncherVersion = $LauncherVersion;
}
"@
[System.IO.File]::WriteAllText("$src\Config.cs", $config, (New-Object System.Text.UTF8Encoding $false))

$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
# launcher 21: a captura própria usa as partes do Windows de captura de tela (Windows.Graphics.Capture)
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$winmd = "$env:WINDIR\System32\WinMetadata"
foreach ($f in "$winmd\Windows.Foundation.winmd", "$winmd\Windows.Graphics.winmd", "$winmd\Windows.Security.winmd", "$fw\System.Runtime.WindowsRuntime.dll") {
  if (-not (Test-Path $f)) { throw "falta $f (precisa do Windows 10/11 com o .NET Framework 4.5 ou mais novo)" }
}
$exe = "$root\Concorde.exe"
# um .exe só: é o programa, e com "setup" no nome do arquivo é o instalador (um arquivo pra assinar por versão)
if ($Stage -ne 'site') {
  & $csc /nologo /target:winexe /optimize+ /out:"$exe" /win32icon:"$src\TelaCall.ico" `
    /resource:"$root\TelaCall.html,TelaCall.html" /resource:"$src\TelaCall.ico,Concorde.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll /r:Microsoft.CSharp.dll /r:System.Core.dll /r:System.Security.dll `
    /r:"$fw\System.Runtime.dll" /r:"$fw\System.Runtime.WindowsRuntime.dll" /r:"$fw\System.Runtime.InteropServices.WindowsRuntime.dll" `
    /r:"$winmd\Windows.Foundation.winmd" /r:"$winmd\Windows.Graphics.winmd" /r:"$winmd\Windows.Security.winmd" `
    "$src\Launcher.cs" "$src\AppAudio.cs" "$src\Activity.cs" "$src\Setup.cs" "$src\ScreenCapture.cs" "$src\Config.cs"
  if ($LASTEXITCODE -ne 0) { throw "falhou a compilação" }
  Write-Host "OK: $exe (app v$appVersion, exe v$LauncherVersion)"
}
if ($Stage -eq 'exe') { return }   # build automático: para aqui, assina o .exe e chama de novo com -Stage site

# instalador = o mesmo arquivo com outro nome
$setup = "$root\Concorde Setup.exe"
Copy-Item $exe $setup -Force
Write-Host "OK: $setup"

# cópia do instalador direto em Documentos, pra achar fácil
$docs = Split-Path $root
try { Copy-Item $setup "$docs\Concorde Setup.exe" -Force -ErrorAction Stop; Write-Host "OK: $docs\Concorde Setup.exe" }
catch { Write-Host "AVISO: não deu pra copiar o instalador pra Documentos" }

# pasta "site": é ela que vai pro GitHub. O link abre o app no navegador
# e os .exe buscam aqui as atualizações (version.json + index.html + o .exe novo)
New-Item -ItemType Directory -Force "$root\site" | Out-Null
Copy-Item "$root\TelaCall.html" "$root\site\index.html" -Force
Copy-Item $exe "$root\site\concorde.exe" -Force
Copy-Item $setup "$root\site\concorde-setup.exe" -Force
$version = "{`"version`": $appVersion, `"launcher`": $LauncherVersion, `"exe`": `"concorde.exe`"}"
[System.IO.File]::WriteAllText("$root\site\version.json", $version, (New-Object System.Text.UTF8Encoding $false))
Write-Host "OK: $root\site (index.html, version.json, concorde.exe, concorde-setup.exe)"
if (-not $updateUrl) { Write-Host "AVISO: fonte\update-url.txt vazio, a atualização automática fica desligada" }
