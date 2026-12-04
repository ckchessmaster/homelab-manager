import fs from 'node:fs'
import path from 'node:path'
import { defineConfig, devices } from '@playwright/test'

const libPath = '/home/ckingdon/.cache/playwright-libs/extracted/usr/lib/x86_64-linux-gnu'
if (fs.existsSync(libPath) && !process.env.LD_LIBRARY_PATH?.includes(libPath)) {
  process.env.LD_LIBRARY_PATH = process.env.LD_LIBRARY_PATH
    ? `${libPath}:${process.env.LD_LIBRARY_PATH}`
    : libPath
}

const nodeBinPath = '/home/ckingdon/.nvm/versions/node/v24.20.0/bin'
const hasLocalNvmBin = fs.existsSync(path.join(nodeBinPath, 'npm'))
if (hasLocalNvmBin && !process.env.PATH?.includes(nodeBinPath)) {
  process.env.PATH = `${nodeBinPath}:${process.env.PATH || ''}`
}

const npmCommand = hasLocalNvmBin ? `${nodeBinPath}/npm run dev` : 'npm run dev'

export default defineConfig({
  testDir: './e2e',
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 2 : 0,
  workers: process.env.CI ? 1 : undefined,
  reporter: [
    ['list'],
    ['html', { open: 'never' }],
  ],
  use: {
    baseURL: 'http://localhost:5173',
    trace: 'on-first-retry',
    screenshot: 'only-on-failure',
    colorScheme: 'dark',
    viewport: { width: 1280, height: 800 },
  },
  projects: [
    {
      name: 'chromium-desktop',
      use: { ...devices['Desktop Chrome'] },
      testIgnore: /.*mobile.*\.spec\.ts/,
    },
    {
      name: 'mobile-chrome',
      use: { ...devices['Pixel 7'] },
      testMatch: /.*mobile.*\.spec\.ts/,
    },
    {
      name: 'mobile-ios',
      use: {
        ...devices['iPhone 14'],
        defaultBrowserType: 'chromium',
      },
      testMatch: /.*mobile.*\.spec\.ts/,
    },
  ],
  webServer: {
    command: npmCommand,
    port: 5173,
    reuseExistingServer: !process.env.CI,
    timeout: 30000,
    stdout: 'pipe',
    stderr: 'pipe',
    ...(hasLocalNvmBin
      ? {
          env: {
            PATH: `${nodeBinPath}:${process.env.PATH || ''}`,
          },
        }
      : {}),
  },
})
