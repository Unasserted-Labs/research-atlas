import { defineConfig } from '@playwright/test';
import { mkdtempSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(fileURLToPath(new URL('.', import.meta.url)), '../..');
const data = mkdtempSync(join(tmpdir(), 'atlas-browser-'));
export default defineConfig({
  testDir: '.',
  testMatch: 'workspace.spec.ts',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  timeout: 45000,
  reporter: 'list',
  use: { baseURL: 'http://127.0.0.1:5173', headless: true, actionTimeout: 15000, viewport: { width: 1536, height: 1000 }, launchOptions: process.env.ATLAS_BROWSER_LAUNCH_OPTIONS ? JSON.parse(readFileSync(process.env.ATLAS_BROWSER_LAUNCH_OPTIONS, 'utf8')) : undefined },
  webServer: [
    {
      command: 'dotnet run --no-build --project src/Atlas.Api/Atlas.Api.csproj --no-launch-profile --urls http://127.0.0.1:5188',
      cwd: root,
      url: 'http://127.0.0.1:5188/health',
      reuseExistingServer: false,
      timeout: 60000,
      env: { ASPNETCORE_ENVIRONMENT: 'Development', DOTNET_CLI_TELEMETRY_OPTOUT: '1',
        Data__SqlitePath: join(data, 'atlas.db'), Research__DataPath: join(data, 'provider'),
        Research__Provider: 'demo', OpenAI__ApiKey: '', OPENAI_API_KEY: '', Omnigraph__Url: '' },
    },
    {
      command: 'npm run dev -- --host 127.0.0.1', cwd: join(root, 'src/Atlas.Web'),
      url: 'http://127.0.0.1:5173', reuseExistingServer: false, timeout: 30000,
      env: { ATLAS_API_URL: 'http://127.0.0.1:5188', PORT: '5173' },
    },
  ],
});
