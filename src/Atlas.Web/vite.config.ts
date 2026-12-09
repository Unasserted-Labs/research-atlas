import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';

const target = process.env.services__api__http__0 || process.env.ATLAS_API_URL || 'http://127.0.0.1:5188';
export default defineConfig({
  plugins: [react()],
  server: {
    host: '127.0.0.1',
    port: Number(process.env.PORT || '5173'),
    strictPort: true,
    proxy: { '/api': { target, changeOrigin: true }, '/auth': { target, changeOrigin: true } },
  },
  preview: { host: '127.0.0.1', port: 4173 },
  build: { sourcemap: true },
});
