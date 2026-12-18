const { app, BrowserWindow, Menu, dialog, shell, ipcMain } = require('electron');
const path = require('node:path');
const { readFileSync } = require('node:fs');
const { options, startHost, webUrl, browserLink, folderPicker } = require('./host.cjs');

let window, host, quitting = false;

function openBrowser(url) {
  shell.openExternal(url).catch(() => dialog.showErrorBox('ATLAS', 'Could not open your browser.'));
}

function secureWindow(contents, origin) {
  contents.setUserAgent(contents.getUserAgent() + ' AtlasDesktop/1');
  const canCopy = (sender, permission, url) => sender === contents && permission === 'clipboard-sanitized-write'
    && webUrl(url)?.origin === origin;
  contents.session.setPermissionRequestHandler((sender, permission, callback, details) =>
    callback(canCopy(sender, permission, details.requestingUrl)));
  contents.session.setPermissionCheckHandler(canCopy);
  contents.session.webRequest.onHeadersReceived({ urls: ['http://127.0.0.1/*'] }, (details, callback) => {
    const policy = "default-src 'self'; frame-src 'none'; frame-ancestors 'none'; object-src 'none'; " +
      "base-uri 'none'; form-action 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' blob: data:";
    callback({ responseHeaders: { ...details.responseHeaders, 'Content-Security-Policy': [policy] } });
  });
  contents.on('will-frame-navigate', event => {
    if (!event.isMainFrame || webUrl(event.url)?.origin !== origin) event.preventDefault();
  });
  contents.on('will-redirect', (event, url) => {
    if (webUrl(url)?.origin !== origin) event.preventDefault();
  });
  contents.setWindowOpenHandler(({ url }) => {
    const link = browserLink(url, origin);
    if (link) openBrowser(link);
    return { action: 'deny' };
  });
}

function fail(message) {
  if (quitting) return;
  dialog.showErrorBox('ATLAS', message);
  app.quit();
}

async function launch() {
  const { origin, args } = options(process.argv.slice(1));
  window = new BrowserWindow({
    title: 'ATLAS', icon: path.join(__dirname, 'atlas.png'),
    width: 1320, height: 900, minWidth: 800, minHeight: 560, autoHideMenuBar: true,
    webPreferences: {
      sandbox: true, contextIsolation: true, nodeIntegration: false, webviewTag: false,
      preload: path.join(__dirname, 'preload.cjs'),
    },
  });
  secureWindow(window.webContents, origin);
  Menu.setApplicationMenu(null);
  const splash = readFileSync(path.join(__dirname, 'loading.html'), 'utf8')
    .replace('atlas.png', 'data:image/png;base64,' + readFileSync(path.join(__dirname, 'atlas.png')).toString('base64'));
  await window.loadURL('data:text/html;charset=utf-8,' + encodeURIComponent(splash));
  if (quitting) return;
  const executable = process.platform === 'win32' ? 'Atlas.exe' : 'Atlas';
  host = startHost(path.join(process.resourcesPath, executable), args);
  await host.ready;
  if (quitting) return;
  host.exited.then(() => fail('The local Atlas service stopped. Reopen Atlas to resume your work.'));
  ipcMain.handle('atlas:choose-folder', folderPicker(window, origin, dialog));
  await window.loadURL(origin + '/');
  Menu.setApplicationMenu(Menu.buildFromTemplate([
    { label: '&File', submenu: [
      { label: 'Open in browser', click: () => openBrowser(origin + '/') },
      { type: 'separator' }, { role: 'quit', accelerator: 'Ctrl+Q' },
    ] },
    { role: 'editMenu' },
    { label: '&View', submenu: [{ role: 'reload' }, { role: 'resetZoom' }, { role: 'zoomIn' },
      { role: 'zoomOut' }, { role: 'togglefullscreen' }] },
  ]));
}

if (!app.requestSingleInstanceLock()) {
  app.quit();
} else {
  app.on('second-instance', () => {
    if (quitting || !window || window.isDestroyed()) return;
    if (window.isMinimized()) window.restore();
    window.focus();
  });
  app.on('window-all-closed', () => app.quit());
  app.on('before-quit', event => {
    if (host) event.preventDefault();
    if (quitting) return;
    quitting = true;
    if (host) host.stop().finally(() => app.exit());
  });
  app.whenReady().then(launch).catch(() =>
    fail('Could not start ATLAS. Close any other Atlas server using this data directory or port, then check the installation and launch options.'));
}
