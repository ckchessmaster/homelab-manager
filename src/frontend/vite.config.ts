import { defineConfig, loadEnv, type Plugin } from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import path from 'path'
import fs from 'fs'
import crypto from 'crypto'

function collectShellAssets(distDir: string): string[] {
  const results: string[] = ['/']
  const walk = (dir: string, relPrefix: string) => {
    if (!fs.existsSync(dir)) return
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const fullPath = path.join(dir, entry.name)
      const relPath = relPrefix ? `${relPrefix}/${entry.name}` : entry.name
      if (entry.isDirectory()) {
        if (entry.name === 'assets' || entry.name === 'icons') {
          walk(fullPath, relPath)
        }
      } else {
        const isRootShell =
          relPath === 'index.html' ||
          relPath === 'manifest.webmanifest' ||
          relPath === 'favicon.svg'
        const isAsset =
          (relPath.startsWith('assets/') && /\.(js|css)$/.test(relPath)) ||
          (relPath.startsWith('icons/') && /\.png$/.test(relPath))
        if (isRootShell || isAsset) {
          results.push(`/${relPath}`)
        }
      }
    }
  }
  walk(distDir, '')
  return Array.from(new Set(results)).sort()
}

function controlplanePwaPlugin(): Plugin {
  let outDir = 'dist'
  let rootDir = process.cwd()
  return {
    name: 'controlplane-pwa-sw',
    apply: 'build',
    configResolved(config) {
      rootDir = config.root
      outDir = config.build.outDir || 'dist'
    },
    closeBundle() {
      const resolvedOut = path.resolve(rootDir, outDir)
      const swPath = path.join(resolvedOut, 'sw.js')
      if (!fs.existsSync(swPath)) return

      const assets = collectShellAssets(resolvedOut)
      const hash = crypto.createHash('sha256')
      for (const assetUrl of assets) {
        hash.update(assetUrl)
        const filePath = assetUrl === '/' ? path.join(resolvedOut, 'index.html') : path.join(resolvedOut, assetUrl.slice(1))
        if (fs.existsSync(filePath) && fs.statSync(filePath).isFile()) {
          hash.update(fs.readFileSync(filePath))
        }
      }
      const version = hash.digest('hex').slice(0, 12)

      let swSource = fs.readFileSync(swPath, 'utf-8')
      swSource = swSource.replace(
        "const SW_VERSION = '__CP_SW_VERSION__'",
        `const SW_VERSION = '${version}'`
      )
      swSource = swSource.replace(
        "const PRECACHE_ASSETS = ['/', '/index.html', '/manifest.webmanifest', '/favicon.svg']",
        `const PRECACHE_ASSETS = ${JSON.stringify(assets)}`
      )
      fs.writeFileSync(swPath, swSource, 'utf-8')
    },
  }
}

// https://vite.dev/config/
export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, process.cwd(), '')
  const apiTarget =
    process.env.services__api__http__0 ||
    process.env.SERVICES__API__HTTP__0 ||
    process.env.services__api__https__0 ||
    process.env.SERVICES__API__HTTPS__0 ||
    env.VITE_API_URL ||
    'http://localhost:5029'

  return {
    plugins: [react(), tailwindcss(), controlplanePwaPlugin()],
    resolve: {
      alias: {
        '@': path.resolve(import.meta.dirname, './src'),
      },
    },
    server: {
      host: '0.0.0.0',
      port: process.env.PORT ? parseInt(process.env.PORT) : 5173,
      strictPort: true,
      proxy: {
        '/api': {
          target: apiTarget,
          changeOrigin: true,
          secure: false,
        },
        '/hubs': {
          target: apiTarget,
          changeOrigin: true,
          secure: false,
          ws: true,
        },
        '/alive': {
          target: apiTarget,
          changeOrigin: true,
          secure: false,
        },
        '/health': {
          target: apiTarget,
          changeOrigin: true,
          secure: false,
        },
      },
    },
  }
})
