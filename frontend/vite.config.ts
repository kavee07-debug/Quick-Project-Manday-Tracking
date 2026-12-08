import { execSync } from 'node:child_process'
import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

// Build stamp shown when hovering the Develop / Production badge: a version made from the build
// time (yyyy.MM.dd.HHmm, the build machine's clock) plus the git commit it was built from —
// "+แก้ไข" when the working tree had uncommitted changes, so such a build is never mistaken for
// the commit alone.
function git(cmd: string): string {
  try { return execSync(`git ${cmd}`, { stdio: ['ignore', 'pipe', 'ignore'] }).toString().trim() } catch { return '' }
}
const now = new Date()
const pad = (n: number) => String(n).padStart(2, '0')
const version = `${now.getFullYear()}.${pad(now.getMonth() + 1)}.${pad(now.getDate())}.${pad(now.getHours())}${pad(now.getMinutes())}`
const commit = git('rev-parse --short HEAD') || 'unknown'
const dirty = git('status --porcelain') !== ''

// https://vite.dev/config/
export default defineConfig({
  plugins: [react()],
  define: {
    __APP_VERSION__: JSON.stringify(version),
    __APP_COMMIT__: JSON.stringify(dirty ? `${commit} +แก้ไข` : commit),
  },
  server: {
    port: 4207,
    proxy: {
      // forward API calls to the .NET backend during dev
      '/api': {
        target: 'http://localhost:3007',
        changeOrigin: true,
      },
    },
  },
})
