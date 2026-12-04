let lockCount = 0

/**
 * Reference-counted body scroll lock for overlays (dialogs, sheets, drawers).
 *
 * Locking both <html> and <body> prevents background scrolling on iOS Safari,
 * where `overflow: hidden` on body alone does not stop document scrolling.
 * The counter ensures nested overlays cannot release the lock while another
 * overlay is still open, and the lock is always fully released when the last
 * overlay closes.
 */
export function lockBodyScroll(): () => void {
  lockCount += 1
  document.documentElement.style.overflow = 'hidden'
  document.body.style.overflow = 'hidden'

  let released = false
  return () => {
    if (released) return
    released = true
    lockCount = Math.max(0, lockCount - 1)
    if (lockCount === 0) {
      document.documentElement.style.overflow = ''
      document.body.style.overflow = ''
    }
  }
}

/** Test/diagnostic helper: current number of active scroll locks. */
export function getScrollLockCount(): number {
  return lockCount
}
