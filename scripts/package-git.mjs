// Fetch at build time only. The URLs and SHA-256 values come from desktop/dugite's
// script/embedded-git.json and the signed desktop/dugite-native v2.56.1-1 release.
import { createHash } from 'node:crypto';
import { access, mkdtemp, readFile, rename, rm, writeFile } from 'node:fs/promises';
import { execFileSync } from 'node:child_process';
import path from 'node:path';

const [runtime, output] = process.argv.slice(2);
const distribution = new Map([
  ['win-x64', ['windows-x64', '1f5d4b9bea63233fdf76edd66b5b9555da12e5ca6769fc5bed2937a7d9bd4725']],
  ['linux-x64', ['ubuntu-x64', 'ec5d29407d0cf0a0cbd00bbd89b79a91a8213c03581893fcc5e3709387c9ca19']],
  ['linux-arm64', ['ubuntu-arm64', '6b6ee4dd181bc513d4a5b63be9ddfd11c629c870a6bcd4fa5485ab9348f6e8be']],
  ['osx-x64', ['macOS-x64', '4522e2bdcc52c8f205f5fe561d337a24fa0a16d190ac47eb85fcc09a5fdb9da4']],
  ['osx-arm64', ['macOS-arm64', '50d3cc0c2370304a137f52083912607b458fd05b2e1fed323379a8d264b5582a']],
]).get(runtime);
if (!distribution || !output) throw new Error('Usage: node scripts/package-git.mjs <win-x64|linux-x64|linux-arm64|osx-x64|osx-arm64> <publish directory>');
const [os, checksum] = distribution;
const windows = runtime === 'win-x64';
const tag = 'v2.56.1-1';
const release = 'https://github.com/desktop/dugite-native/releases/download/' + tag;
const archive = `dugite-native-v2.56.1-43cd244-${os}.tar.gz`;
const source = windows ? 'git-for-windows/git' : 'git/git';
const version = windows ? 'v2.56.1.windows.1' : 'v2.56.1';
const marker = 'ATLAS managed Git runtime\n';
const destination = path.resolve(output, 'atlas-git');
const stage = await mkdtemp(path.resolve(output, '.atlas-git-'));

async function download(url) {
  const response = await fetch(url, { signal: AbortSignal.timeout(120000) });
  if (!response.ok) throw new Error(`Download failed (${response.status}) for ${url}`);
  return Buffer.from(await response.arrayBuffer());
}

try {
  const bytes = await download(`${release}/${archive}`);
  if (createHash('sha256').update(bytes).digest('hex') !== checksum) throw new Error('Bundled Git checksum mismatch.');
  const packed = path.join(stage, archive);
  await writeFile(packed, bytes);
  execFileSync('tar', ['-xzf', archive], { cwd: stage, stdio: 'inherit' });
  await rm(packed);
  await access(path.join(stage, windows ? 'cmd/git.exe' : 'bin/git'));
  await access(path.join(stage, windows ? 'ucrt64/libexec/git-core' : 'libexec/git-core'));

  const license = await download(`https://raw.githubusercontent.com/${source}/${version}/COPYING`);
  const blob = createHash('sha1').update(`blob ${license.length}\0`).update(license).digest('hex');
  if (blob !== '536e55524db72bd2acf175208aef4f3dfc148d42') throw new Error('Unexpected Git license file.');
  await writeFile(path.join(stage, 'GIT-COPYING.txt'), license);
  await writeFile(path.join(stage, 'SOURCES.txt'), [
    marker + `Git ${version} (see GIT-COPYING.txt)`,
    `https://github.com/${source}/tree/${version}`,
    `https://github.com/desktop/dugite-native/tree/${tag}`,
    `${release}/${archive}`,
    `SHA-256 ${checksum}`,
    'https://github.com/git-lfs/git-lfs/tree/v3.8.1',
    'https://github.com/git-ecosystem/git-credential-manager/tree/v2.9.1',
    '',
  ].join('\n'));
  // Replace only a prior managed runtime, never a user-provided directory.
  try {
    const previous = await readFile(path.join(destination, 'SOURCES.txt'), 'utf8');
    if (!previous.startsWith(marker)) throw new Error('Unrecognized atlas-git directory.');
    await rm(destination, { recursive: true });
  } catch (e) {
    if (e.code !== 'ENOENT') throw e;
  }
  await rename(stage, destination);
} finally {
  await rm(stage, { recursive: true, force: true });
}
