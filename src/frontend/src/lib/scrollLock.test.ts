import { afterEach, describe, expect, it } from 'vitest'
import { lockBodyScroll, getScrollLockCount } from './scrollLock'

describe('scrollLock', () => {
  afterEach(() => {
    document.documentElement.style.overflow = ''
    document.body.style.overflow = ''
  })

  it('locks both html and body while active', () => {
    const release = lockBodyScroll()

    expect(getScrollLockCount()).toBe(1)
    expect(document.documentElement.style.overflow).toBe('hidden')
    expect(document.body.style.overflow).toBe('hidden')

    release()

    expect(getScrollLockCount()).toBe(0)
    expect(document.documentElement.style.overflow).toBe('')
    expect(document.body.style.overflow).toBe('')
  })

  it('keeps the lock active while nested overlays are open', () => {
    const releaseOuter = lockBodyScroll()
    const releaseInner = lockBodyScroll()

    releaseInner()

    expect(getScrollLockCount()).toBe(1)
    expect(document.documentElement.style.overflow).toBe('hidden')
    expect(document.body.style.overflow).toBe('hidden')

    releaseOuter()

    expect(getScrollLockCount()).toBe(0)
    expect(document.documentElement.style.overflow).toBe('')
    expect(document.body.style.overflow).toBe('')
  })

  it('is idempotent when a release is called twice', () => {
    const release = lockBodyScroll()
    lockBodyScroll()

    release()
    release()

    expect(getScrollLockCount()).toBe(1)
    expect(document.body.style.overflow).toBe('hidden')
  })
})
