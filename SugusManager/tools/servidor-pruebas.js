// Banco de pruebas de la interfaz en un navegador normal, sin abrir SugusManager (útil cuando la app ya está abierta).
// Uso: node servidor-pruebas.js [puerto]
//   /                    → la app entera con datos simulados (mock.js) y la sección de sonidos con packs reales
//   /teclazo-test.html   → solo la pantalla de sonidos, con un puente falso (packs reales, sin teclas globales)
const http = require('http'), fs = require('fs'), path = require('path');
const root = path.resolve(__dirname, '..');
const www = path.join(root, 'wwwroot'), sounds = path.join(root, 'Sonidos');
const port = +process.argv[2] || 5177;
const MIME = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json', '.svg': 'image/svg+xml', '.png': 'image/png', '.ico': 'image/x-icon', '.ogg': 'audio/ogg', '.mp3': 'audio/mpeg', '.wav': 'audio/wav' };

// Lo mismo que hace SoundPackService.List() en la app
function listPacks() {
  const items = [];
  for (const kind of ['Teclado', 'Mouse']) {
    const base = path.join(sounds, kind);
    if (!fs.existsSync(base)) continue;
    for (const dir of fs.readdirSync(base)) {
      const cfg = path.join(base, dir, 'config.json');
      if (!fs.existsSync(cfg)) continue;
      try {
        const c = JSON.parse(fs.readFileSync(cfg, 'utf8').replace(/^﻿/, ''));
        const defs = c.definitions || {};
        const isMouse = kind === 'Mouse' || Object.keys(defs).some(k => k.startsWith('Mouse'));
        items.push({ dir, name: c.name || dir, author: c.author || '', kind: isMouse ? 'mouse' : 'keyboard',
          method: c.definition_method === 'multi' ? 'multi' : 'single', audio_file: c.audio_file || null,
          profiles: [], volume: typeof c.options?.recommended_volume === 'number' ? c.options.recommended_volume : (typeof c.volume === 'number' ? c.volume : 1), definitions: defs });
      } catch (e) { console.warn('pack', dir, e.message); }
    }
  }
  return items;
}
function findPackFile(dir, file) {
  for (const kind of ['Teclado', 'Mouse']) {
    const f = path.join(sounds, kind, path.basename(dir), path.basename(file));
    if (fs.existsSync(f)) return f;
  }
  return null;
}

const BRIDGE = `<script>
window.__tz = { key: null, mouse: null, lang: null };
window.TeclazoBridgeMock = {
  onKey: cb => { window.__tz.key = cb; }, onMouse: cb => { window.__tz.mouse = cb; }, onToggleMute: () => {}, setMute: () => {},
  listPacks: () => fetch('/api/packs').then(r => r.json()),
  readPackFile: (dir, file) => fetch('/api/file?dir=' + encodeURIComponent(dir) + '&file=' + encodeURIComponent(file)).then(r => r.text()),
  importPacks: () => Promise.resolve({ added: [], skipped: [], failed: [] }), openPacksFolder: () => {},
  getBattery: () => Promise.resolve({ enabled: true, devices: [{ id: 'mouse', name: 'VXE Mouse 1K Dongle', type: 'mouse', level: 90, charging: false, via: 'Receptor 2.4G', stale: false }, { id: 'kb', name: 'AK680 MAX', type: 'keyboard', level: 38, charging: true, via: 'Receptor 2.4G', stale: false }] }),
  setBattery: on => Promise.resolve(on), refreshBattery: () => Promise.resolve([]), onBattery: () => {},
};
</script>`;

http.createServer((req, res) => {
  const u = new URL(req.url, 'http://x');
  const send = (code, body, type = 'text/plain; charset=utf-8') => { res.writeHead(code, { 'Content-Type': type, 'Cache-Control': 'no-store' }); res.end(body); };
  try {
    if (u.pathname === '/api/packs') return send(200, JSON.stringify(listPacks()), MIME['.json']);
    if (u.pathname === '/api/file') {
      const f = findPackFile(u.searchParams.get('dir') || '', u.searchParams.get('file') || '');
      return f ? send(200, fs.readFileSync(f).toString('base64')) : send(404, 'no existe');
    }
    if (u.pathname === '/teclazo-test.html') {
      let s = fs.readFileSync(path.join(www, 'teclazo.html'), 'utf8');
      s = s.replace(/<meta http-equiv="Content-Security-Policy"[^>]*>/, '');
      s = s.replace('<script>', BRIDGE + '<script>window.teclazo = window.TeclazoBridgeMock;</script><script>');
      return send(200, s, MIME['.html']);
    }
    let rel = decodeURIComponent(u.pathname === '/' ? '/index.html' : u.pathname);
    const file = path.join(www, path.normalize(rel));
    if (!file.startsWith(www) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) return send(404, 'no existe');
    let body = fs.readFileSync(file);
    if (rel === '/index.html') body = body.toString('utf8').replace('<head>', '<head>' + BRIDGE);
    send(200, body, MIME[path.extname(file).toLowerCase()] || 'application/octet-stream');
  } catch (e) { send(500, String(e)); }
}).listen(port, '127.0.0.1', () => console.log('Banco de pruebas en http://localhost:' + port));
