// Assina uma atualização do Concorde (launcher 17 em diante só aceita o que estiver assinado).
// A chave PRIVADA fica só no PC do dono: %USERPROFILE%\Concorde-chave\chave-privada-atualizacao.pem
// (cópia em Documentos\Concorde-chave). Nunca coloque ela no GitHub.
//
// Uso:
//   node fonte/assinar.js app TelaCall.html            -> assina o app (versão lida de APP_VERSION)
//   node fonte/assinar.js exe concorde.exe 17          -> assina o .exe do launcher 17 (o que o build publicou no site)
// Atualiza o assinatura.json ao lado do TelaCall.html; depois é só publicar esse arquivo junto.
const fs = require('fs'), path = require('path'), crypto = require('crypto'), os = require('os');
const [kind, file, verArg] = process.argv.slice(2);
if (!['app', 'exe'].includes(kind) || !file) { console.error('uso: node assinar.js app|exe <arquivo> [versão]'); process.exit(1); }
const keyFile = process.env.CONCORDE_CHAVE || path.join(os.homedir(), 'Concorde-chave', 'chave-privada-atualizacao.pem');
const key = crypto.createPrivateKey(fs.readFileSync(keyFile));
const data = fs.readFileSync(file);
let v = parseInt(verArg, 10);
if (kind === 'app' && !v) { const m = /const APP_VERSION = (\d+);/.exec(data.toString('utf8')); v = m && +m[1]; }
if (!v) { console.error('versão não encontrada'); process.exit(1); }
const sha = crypto.createHash('sha256').update(data).digest('hex');
const sig = crypto.sign('sha256', Buffer.from(`concorde-${kind}|${v}|${sha}`, 'utf8'), key).toString('base64');
const out = path.join(__dirname, '..', 'assinatura.json');
let all = {}; try { all = JSON.parse(fs.readFileSync(out, 'utf8')); } catch {}
all[kind] = { v, sha, sig };
fs.writeFileSync(out, JSON.stringify(all, null, 1));
console.log(`assinado: ${kind} v${v} sha256 ${sha.slice(0, 16)}… -> ${out}`);
