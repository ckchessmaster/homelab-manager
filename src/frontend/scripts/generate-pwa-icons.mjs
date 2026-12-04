import fs from 'node:fs'
import path from 'node:path'
import zlib from 'node:zlib'

const outDir = path.resolve(import.meta.dirname, '../public/icons')
fs.mkdirSync(outDir, { recursive: true })

function buildSvg({ size, maskable = false, appleTouch = false, badge = false }) {
  if (badge) {
    return `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" viewBox="0 0 64 64" fill="none">
  <g stroke="#ffffff" stroke-width="4.2" stroke-linecap="round" stroke-linejoin="round" fill="none">
    <path d="M32 13L11 23.5 32 34l21-10.5L32 13z" fill="#ffffff" fill-opacity="0.25" />
    <path d="M11 33.5l21 10.5 21-10.5" />
    <path d="M11 43.5L32 54l21-10.5" />
  </g>
</svg>`
  }

  if (appleTouch) {
    return `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" viewBox="0 0 64 64" fill="none">
  <defs>
    <linearGradient id="cp-grad" x1="0" y1="0" x2="64" y2="64" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#0ea5e9" />
      <stop offset="100%" stop-color="#0369a1" />
    </linearGradient>
  </defs>
  <rect width="64" height="64" fill="url(#cp-grad)" />
  <g stroke="#ffffff" stroke-width="3.2" stroke-linecap="round" stroke-linejoin="round" fill="none">
    <path d="M32 14L14 23l18 9 18-9-18-9z" fill="#ffffff" fill-opacity="0.18" />
    <path d="M14 32l18 9 18-9" />
    <path d="M14 41l18 9 18-9" />
  </g>
</svg>`
  }

  if (maskable) {
    // Full-bleed zinc-950 canvas with brand mark inside inner 68% safe zone
    return `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" viewBox="0 0 64 64" fill="none">
  <defs>
    <linearGradient id="cp-grad" x1="12" y1="12" x2="52" y2="52" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#0ea5e9" />
      <stop offset="100%" stop-color="#0369a1" />
    </linearGradient>
  </defs>
  <rect width="64" height="64" fill="#09090b" />
  <rect x="11" y="11" width="42" height="42" rx="10" fill="url(#cp-grad)" />
  <g stroke="#ffffff" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" fill="none">
    <path d="M32 20L20.5 25.8 32 31.6l11.5-5.8L32 20z" fill="#ffffff" fill-opacity="0.18" />
    <path d="M20.5 32L32 37.8 43.5 32" />
    <path d="M20.5 38.2L32 44l11.5-5.8" />
  </g>
</svg>`
  }

  return `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" viewBox="0 0 64 64" fill="none">
  <defs>
    <linearGradient id="cp-grad" x1="0" y1="0" x2="64" y2="64" gradientUnits="userSpaceOnUse">
      <stop offset="0%" stop-color="#0ea5e9" />
      <stop offset="100%" stop-color="#0369a1" />
    </linearGradient>
  </defs>
  <rect width="64" height="64" rx="14" fill="url(#cp-grad)" />
  <g stroke="#ffffff" stroke-width="3.2" stroke-linecap="round" stroke-linejoin="round" fill="none">
    <path d="M32 14L14 23l18 9 18-9-18-9z" fill="#ffffff" fill-opacity="0.18" />
    <path d="M14 32l18 9 18-9" />
    <path d="M14 41l18 9 18-9" />
  </g>
</svg>`
}

async function tryPlaywrightRasterize(targets) {
  const libPath = '/home/ckingdon/.cache/playwright-libs/extracted/usr/lib/x86_64-linux-gnu'
  if (fs.existsSync(libPath) && !process.env.LD_LIBRARY_PATH?.includes(libPath)) {
    process.env.LD_LIBRARY_PATH = `${libPath}:${process.env.LD_LIBRARY_PATH || ''}`
  }

  const { chromium } = await import('playwright')
  const browser = await chromium.launch({ headless: true })
  try {
    for (const target of targets) {
      const page = await browser.newPage({
        viewport: { width: target.size, height: target.size },
        deviceScaleFactor: 1,
      })
      const svg = buildSvg(target)
      await page.setContent(
        `<!doctype html><html><body style="margin:0;padding:0;background:transparent;overflow:hidden;">${svg}</body></html>`
      )
      await page.screenshot({
        path: path.join(outDir, target.file),
        omitBackground: Boolean(target.transparent),
      })
      await page.close()
    }
  } finally {
    await browser.close()
  }
}

// Pure-Node PNG encoder fallback when Chromium libs are unavailable
function crc32(buf) {
  let c = 0xffffffff
  for (let i = 0; i < buf.length; i++) {
    c ^= buf[i]
    for (let k = 0; k < 8; k++) {
      c = (c >>> 1) ^ (c & 1 ? 0xedb88320 : 0)
    }
  }
  return (c ^ 0xffffffff) >>> 0
}

function pngChunk(type, data) {
  const len = Buffer.alloc(4)
  len.writeUInt32BE(data.length, 0)
  const typeBuf = Buffer.from(type, 'ascii')
  const crcBuf = Buffer.alloc(4)
  crcBuf.writeUInt32BE(crc32(Buffer.concat([typeBuf, data])), 0)
  return Buffer.concat([len, typeBuf, data, crcBuf])
}

function encodePng(width, height, rgba) {
  const stride = width * 4 + 1
  const raw = Buffer.alloc(stride * height)
  for (let y = 0; y < height; y++) {
    raw[y * stride] = 0 // filter type 0
    rgba.copy(raw, y * stride + 1, y * width * 4, (y + 1) * width * 4)
  }
  const ihdr = Buffer.alloc(13)
  ihdr.writeUInt32BE(width, 0)
  ihdr.writeUInt32BE(height, 4)
  ihdr[8] = 8 // bit depth
  ihdr[9] = 6 // RGBA
  const compressed = zlib.deflateSync(raw, { level: 9 })
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    pngChunk('IHDR', ihdr),
    pngChunk('IDAT', compressed),
    pngChunk('IEND', Buffer.alloc(0)),
  ])
}

function distToSegment(px, py, x1, y1, x2, y2) {
  const dx = x2 - x1
  const dy = y2 - y1
  const lenSq = dx * dx + dy * dy
  const t = lenSq === 0 ? 0 : Math.max(0, Math.min(1, ((px - x1) * dx + (py - y1) * dy) / lenSq))
  const projX = x1 + t * dx
  const projY = y1 + t * dy
  return Math.hypot(px - projX, py - projY)
}

function pointInDiamond(px, py, cx, cy, hw, hh) {
  return Math.abs(px - cx) / hw + Math.abs(py - cy) / hh <= 1
}

function roundedRectSdf(px, py, x, y, w, h, r) {
  const cx = x + w / 2
  const cy = y + h / 2
  const qx = Math.abs(px - cx) - (w / 2 - r)
  const qy = Math.abs(py - cy) - (h / 2 - r)
  const out = Math.hypot(Math.max(qx, 0), Math.max(qy, 0))
  const inside = Math.min(Math.max(qx, qy), 0)
  return out + inside - r
}

function fallbackRasterize({ size, maskable = false, appleTouch = false, badge = false }) {
  const rgba = Buffer.alloc(size * size * 4)
  const scale = size / 64

  for (let py = 0; py < size; py++) {
    for (let px = 0; px < size; px++) {
      // Normalize to 64x64 viewBox
      const x = (px + 0.5) / scale
      const y = (py + 0.5) / scale

      let r = 0
      let g = 0
      let b = 0
      let a = 0

      if (badge) {
        const dTop = Math.min(
          distToSegment(x, y, 32, 13, 11, 23.5),
          distToSegment(x, y, 11, 23.5, 32, 34),
          distToSegment(x, y, 32, 34, 53, 23.5),
          distToSegment(x, y, 53, 23.5, 32, 13)
        )
        const dMid = Math.min(
          distToSegment(x, y, 11, 33.5, 32, 44),
          distToSegment(x, y, 32, 44, 53, 33.5)
        )
        const dBot = Math.min(
          distToSegment(x, y, 11, 43.5, 32, 54),
          distToSegment(x, y, 32, 54, 53, 43.5)
        )
        const strokeDist = Math.min(dTop, dMid, dBot) - 2.1
        const strokeAlpha = Math.max(0, Math.min(1, 0.5 - strokeDist * scale))
        const fillAlpha = pointInDiamond(x, y, 32, 23.5, 21, 10.5) ? 0.25 : 0
        const alpha = Math.max(strokeAlpha, fillAlpha)
        r = 255
        g = 255
        b = 255
        a = Math.round(alpha * 255)
      } else {
        let boxX = 0
        let boxY = 0
        let boxS = 64
        let boxR = appleTouch ? 0 : 14
        let iconScale = 1
        let strokeHalf = 1.6

        if (maskable) {
          // Zinc-950 base
          r = 9
          g = 9
          b = 11
          a = 255
          boxX = 11
          boxY = 11
          boxS = 42
          boxR = 10
          iconScale = 0.64
          strokeHalf = 1.2
        }

        const sdf = roundedRectSdf(x, y, boxX, boxY, boxS, boxS, boxR)
        const boxAlpha = Math.max(0, Math.min(1, 0.5 - sdf * scale))
        if (boxAlpha > 0) {
          const t = Math.max(0, Math.min(1, ((x - boxX) + (y - boxY)) / (2 * boxS)))
          const gr = 14 + (3 - 14) * t
          const gg = 165 + (105 - 165) * t
          const gb = 233 + (161 - 233) * t
          if (maskable) {
            r = r * (1 - boxAlpha) + gr * boxAlpha
            g = g * (1 - boxAlpha) + gg * boxAlpha
            b = b * (1 - boxAlpha) + gb * boxAlpha
          } else {
            r = gr
            g = gg
            b = gb
            a = Math.round(boxAlpha * 255)
          }
        }

        // Layers glyph
        const ix = (x - 32) / iconScale + 32
        const iy = (y - 32) / iconScale + 32
        const dTop = Math.min(
          distToSegment(ix, iy, 32, 14, 14, 23),
          distToSegment(ix, iy, 14, 23, 32, 32),
          distToSegment(ix, iy, 32, 32, 50, 23),
          distToSegment(ix, iy, 50, 23, 32, 14)
        )
        const dMid = Math.min(
          distToSegment(ix, iy, 14, 32, 32, 41),
          distToSegment(ix, iy, 32, 41, 50, 32)
        )
        const dBot = Math.min(
          distToSegment(ix, iy, 14, 41, 32, 50),
          distToSegment(ix, iy, 32, 50, 50, 41)
        )
        const strokeDist = Math.min(dTop, dMid, dBot) - strokeHalf
        const strokeAlpha = Math.max(0, Math.min(1, 0.5 - strokeDist * scale * iconScale))
        const fillAlpha = pointInDiamond(ix, iy, 32, 23, 18, 9) ? 0.18 : 0
        const fgAlpha = Math.max(strokeAlpha, fillAlpha) * (a > 0 ? 1 : 0)
        if (fgAlpha > 0) {
          r = r * (1 - fgAlpha) + 255 * fgAlpha
          g = g * (1 - fgAlpha) + 255 * fgAlpha
          b = b * (1 - fgAlpha) + 255 * fgAlpha
        }
      }

      const idx = (py * size + px) * 4
      rgba[idx] = Math.round(r)
      rgba[idx + 1] = Math.round(g)
      rgba[idx + 2] = Math.round(b)
      rgba[idx + 3] = Math.round(a)
    }
  }

  return encodePng(size, size, rgba)
}

const targets = [
  { file: 'icon-192.png', size: 192, transparent: true },
  { file: 'icon-512.png', size: 512, transparent: true },
  { file: 'icon-maskable-512.png', size: 512, maskable: true, transparent: false },
  { file: 'apple-touch-icon.png', size: 180, appleTouch: true, transparent: false },
  { file: 'badge-72.png', size: 72, badge: true, transparent: true },
]

async function main() {
  try {
    await tryPlaywrightRasterize(targets)
    console.log('[PWA Icons] Generated PNG icon suite via Playwright Chromium.')
  } catch (err) {
    console.warn(`[PWA Icons] Playwright Chromium unavailable (${err.message}), using pure-Node PNG rasterizer fallback.`)
    for (const target of targets) {
      const png = fallbackRasterize(target)
      fs.writeFileSync(path.join(outDir, target.file), png)
    }
    console.log('[PWA Icons] Generated PNG icon suite via pure-Node rasterizer.')
  }
}

await main()
