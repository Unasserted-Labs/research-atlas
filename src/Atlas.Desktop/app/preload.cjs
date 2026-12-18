const { contextBridge, ipcRenderer } = require('electron');

// No filesystem or general IPC access. The main process checks the exact service origin.
if (process.isMainFrame && location.protocol === 'http:' && location.hostname === '127.0.0.1') {
  contextBridge.exposeInMainWorld('atlasDesktop', {
    chooseFolder: () => ipcRenderer.invoke('atlas:choose-folder'),
  });
}
