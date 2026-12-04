import { useContext } from 'react'
import { PwaContext, detectIos, detectStandalone, type PwaContextValue } from './PwaContext'

const FALLBACK_NOOP_VALUE: Omit<PwaContextValue, 'isOnline' | 'isStandalone' | 'isIos'> = {
  canPromptInstall: false,
  promptInstall: async () => false,
  updateAvailable: false,
  applyUpdate: () => {},
  dismissUpdate: () => {},
  checkForUpdates: async () => false,
  swRegistration: null,
  installModalOpen: false,
  openInstallModal: () => {},
  closeInstallModal: () => {},
  subscribeNavigate: () => () => {},
}

export function usePwa(): PwaContextValue {
  const ctx = useContext(PwaContext)
  if (ctx) return ctx
  return {
    ...FALLBACK_NOOP_VALUE,
    isOnline: typeof navigator !== 'undefined' ? navigator.onLine : true,
    isStandalone: detectStandalone(),
    isIos: detectIos(),
  }
}
