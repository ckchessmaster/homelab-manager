interface SemVersion {
  major: number
  minor: number
  patch: number
  /** Optional 4th numeric segment (0 when absent); participates in ordering. */
  revision: number
  prerelease: string | null
}

function parseSemver(raw?: string | null): SemVersion | null {
  if (!raw) return null
  let s = raw.trim()
  if (!s) return null
  if (s.startsWith('v') || s.startsWith('V')) {
    s = s.slice(1)
  }

  const plusIdx = s.indexOf('+')
  if (plusIdx >= 0) {
    s = s.slice(0, plusIdx)
  }

  let prerelease: string | null = null
  const dashIdx = s.indexOf('-')
  if (dashIdx >= 0) {
    prerelease = s.slice(dashIdx + 1)
    if (!prerelease) return null
    s = s.slice(0, dashIdx)
  }

  const parts = s.split('.')
  if (parts.length < 3 || parts.length > 4) return null

  const nums = parts.map((p) => (/^\d+$/.test(p) ? Number(p) : NaN))
  if (nums.some((n) => !Number.isInteger(n) || n < 0)) return null

  return {
    major: nums[0],
    minor: nums[1],
    patch: nums[2],
    revision: nums[3] ?? 0,
    prerelease,
  }
}

/**
 * Compares two SemVer strings. Returns -1 when a < b, 0 when equal, 1 when a > b,
 * or null if either string cannot be parsed.
 */
export function compareSemver(a: string, b: string): number | null {
  const la = parseSemver(a)
  const rb = parseSemver(b)
  if (!la || !rb) return null

  if (la.major !== rb.major) return la.major < rb.major ? -1 : 1
  if (la.minor !== rb.minor) return la.minor < rb.minor ? -1 : 1
  if (la.patch !== rb.patch) return la.patch < rb.patch ? -1 : 1
  if (la.revision !== rb.revision) return la.revision < rb.revision ? -1 : 1

  if (la.prerelease === null && rb.prerelease === null) return 0
  if (la.prerelease === null) return 1
  if (rb.prerelease === null) return -1

  const lIds = la.prerelease.split('.')
  const rIds = rb.prerelease.split('.')
  const len = Math.min(lIds.length, rIds.length)

  for (let i = 0; i < len; i++) {
    const lIsNum = /^\d+$/.test(lIds[i])
    const rIsNum = /^\d+$/.test(rIds[i])

    if (lIsNum && rIsNum) {
      const lNum = Number(lIds[i])
      const rNum = Number(rIds[i])
      if (lNum !== rNum) return lNum < rNum ? -1 : 1
    } else if (lIsNum) {
      return -1
    } else if (rIsNum) {
      return 1
    } else if (lIds[i] !== rIds[i]) {
      return lIds[i] < rIds[i] ? -1 : 1
    }
  }

  if (lIds.length === rIds.length) return 0
  return lIds.length < rIds.length ? -1 : 1
}

/**
 * Returns true only when both strings parse as SemVer and candidate > current.
 */
export function isNewerVersion(candidate?: string | null, current?: string | null): boolean {
  if (!candidate || !current) return false
  return compareSemver(candidate, current) === 1
}
