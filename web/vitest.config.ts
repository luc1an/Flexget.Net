import { getBuildMetadata } from './buildMetadata';
import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';

export default defineConfig({
  define: { __BUILD_METADATA__: JSON.stringify(getBuildMetadata()) },
  plugins: [react()],
  test: { environment: 'jsdom', include: ['tests/**/*.test.{ts,tsx}'], restoreMocks: true },
});
