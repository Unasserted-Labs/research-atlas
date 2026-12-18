import { access, chmod, cp } from 'node:fs/promises';
import path from 'node:path';
import { packager } from '@electron/packager';
import { flipFuses, FuseVersion, FuseV1Options as Fuse } from '@electron/fuses';

const windows = process.platform === 'win32';
if ((!windows && process.platform !== 'linux') || process.arch !== 'x64') {
  throw new Error('Build Atlas Desktop on Windows x64 or Linux x64.');
}
const runtime = windows ? 'win-x64' : 'linux-x64';
const artifacts = path.resolve(import.meta.dirname, '../../artifacts');
const backend = path.join(artifacts, 'standalone', runtime, windows ? 'Atlas.exe' : 'Atlas');
await access(backend);
if (!windows) await chmod(backend, 0o755);

// Only the small app directory enters the renderer distribution. No SDK, build tools or user data.
const [directory] = await packager({
  dir: path.join(import.meta.dirname, 'app'),
  name: 'AtlasDesktop',
  out: path.join(artifacts, 'desktop'),
  electronVersion: '45.7.0',
  icon: windows ? path.join(import.meta.dirname, 'atlas.ico') : undefined,
  win32metadata: { ProductName: 'ATLAS', FileDescription: 'ATLAS Desktop' },
  asar: true,
  prune: false,
  overwrite: true,
  extraResource: backend,
});
// Preserve relative links in the Linux Git distribution after the app moves.
await cp(path.join(path.dirname(backend), 'atlas-git'), path.join(directory, 'resources', 'atlas-git'),
  {recursive: true, verbatimSymlinks: true});
const executable = path.join(directory, windows ? 'AtlasDesktop.exe' : 'AtlasDesktop');
await flipFuses(executable, {
  version: FuseVersion.V1,
  [Fuse.RunAsNode]: false,
  [Fuse.EnableNodeOptionsEnvironmentVariable]: false,
  [Fuse.OnlyLoadAppFromAsar]: true,
  [Fuse.GrantFileProtocolExtraPrivileges]: false,
  [Fuse.EnableEmbeddedAsarIntegrityValidation]: windows,
});
console.log('Desktop application', executable);
