import { defineConfig } from 'vite'
import vue from '@vitejs/plugin-vue'

// 开发时 npm run dev（默认 http://localhost:5173），接口转发到本机云端；
// npm run build 直接输出到云端的 wwwroot，由云端提供页面。
export default defineConfig({
  plugins: [vue()],
  server: {
    proxy: {
      '/api': 'http://localhost:5080',
    },
  },
  build: {
    outDir: '../src/RemoteOps.Cloud/wwwroot',
    emptyOutDir: true,
    chunkSizeWarningLimit: 1500,
  },
})
