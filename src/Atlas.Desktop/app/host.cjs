const path = require('node:path');
const { spawn } = require('node:child_process');
const { createInterface } = require('node:readline');

function options(argv) {
  // Never forward Electron switches or arbitrary ASP.NET configuration to the local service.
  let port = '5188', dataDir;
  for (let i = 0; i < argv.length; ++i) {
    if (argv[i] === '--port') {
      port = argv[++i];
      if (!/^[1-9]\d{0,4}$/.test(port) || Number(port) > 65535) throw new Error('Invalid port.');
    } else if (argv[i] === '--data-dir') {
      const dir = argv[++i];
      if (!dir?.trim() || dir.startsWith('--')) throw new Error('Invalid data directory.');
      dataDir = path.resolve(dir);
    }
  }
  return {
    origin: new URL('http://127.0.0.1:' + port).origin,
    args: ['--desktop-host', '--port', port, ...(dataDir ? ['--data-dir', dataDir] : [])],
  };
}

function startHost(executable, args) {
  const child = spawn(executable, args, {
    cwd: path.dirname(executable), windowsHide: true, stdio: ['pipe', 'pipe', 'ignore'],
  });
  child.stdin.on('error', () => {}); // Startup failure can close the pipe before shutdown.
  const exited = new Promise(resolve => child.once('close', resolve));
  const ready = new Promise((resolve, reject) => {
    const lines = createInterface({ input: child.stdout });
    const timer = setTimeout(() => reject(new Error('Atlas startup timed out.')), 90_000);
    child.once('error', reject);
    lines.on('line', line => {
      if (line === 'ATLAS_DESKTOP_READY') {
        clearTimeout(timer);
        resolve();
      }
    });
    lines.once('close', () => {
      clearTimeout(timer);
      reject(new Error('Atlas did not start.'));
    });
  });
  async function stop() {
    // End only our private pipe. Leave separately launched services alone.
    child.stdin.end();
    const timer = setTimeout(() => child.kill('SIGKILL'), 35_000);
    await exited;
    clearTimeout(timer);
  }
  return { ready, exited, stop };
}

function webUrl(raw) {
  try {
    const url = new URL(raw);
    if (['http:', 'https:'].includes(url.protocol) && !url.username && !url.password) return url;
  } catch { /* Deny malformed links. */ }
}

function browserLink(raw, origin) {
  const url = webUrl(raw);
  if (url && url.origin !== origin) return url.href;
}

function folderPicker(window, origin, dialog) {
  let pending = false;
  return async event => {
    const frame = event.senderFrame;
    const allowed = () => !window.isDestroyed() && event.sender === window.webContents &&
      frame && frame === window.webContents.mainFrame && webUrl(frame.url)?.origin === origin;
    if (pending || !allowed()) return null;
    pending = true;
    try {
      const result = await dialog.showOpenDialog(window, {
        title: 'Choose a folder', properties: ['openDirectory'],
      });
      if (!allowed() || result.canceled || result.filePaths.length !== 1) return null;
      return result.filePaths[0];
    } finally {
      pending = false;
    }
  };
}

module.exports = { options, startHost, webUrl, browserLink, folderPicker };
