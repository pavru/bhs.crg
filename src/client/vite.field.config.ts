import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import tailwindcss from '@tailwindcss/vite';
import path from 'node:path';

// Полевой прокси публикует /m и /api/field. Страница и все её зависимости лежат внутри /m.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  publicDir: false,
  resolve: { alias: { '@': path.resolve(__dirname, './src') } },
  build: {
    emptyOutDir: false,
    assetsDir: 'm/assets',
    rolldownOptions: { input: path.resolve(__dirname, 'm/join.html') },
  },
});
