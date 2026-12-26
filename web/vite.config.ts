import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import { getBuildMetadata } from './buildMetadata';

export default defineConfig({
  define: { __BUILD_METADATA__: JSON.stringify(getBuildMetadata()) },
  plugins: [react()],
  server: { port: 5183, proxy: { '/api': { target: process.env.FLEXGET_API_URL ?? 'http://localhost:5080', changeOrigin: true } } },
});
