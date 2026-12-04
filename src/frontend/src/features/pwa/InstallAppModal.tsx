import { Download, Share, PlusSquare, Smartphone, CheckCircle2 } from 'lucide-react'
import {
  Dialog,
  DialogBody,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { usePwa } from './usePwa'

export function InstallAppModal() {
  const {
    installModalOpen,
    closeInstallModal,
    isIos,
    isStandalone,
    canPromptInstall,
    promptInstall,
  } = usePwa()

  return (
    <Dialog open={installModalOpen} onClose={closeInstallModal} maxWidth="md">
      <DialogHeader onClose={closeInstallModal}>
        <div className="flex items-center gap-2.5">
          <div className="h-8 w-8 rounded-lg bg-gradient-to-br from-sky-500 to-sky-700 flex items-center justify-center shrink-0">
            <Smartphone className="h-4 w-4 text-white" />
          </div>
          <div>
            <DialogTitle>Install ControlPlane App</DialogTitle>
            <DialogDescription>
              Add ControlPlane to your home screen for full-screen mobile management and push alerts.
            </DialogDescription>
          </div>
        </div>
      </DialogHeader>

      <DialogBody>
        {isStandalone ? (
          <div className="p-4 rounded-xl bg-emerald-500/10 border border-emerald-500/30 flex items-start gap-3">
            <CheckCircle2 className="h-5 w-5 text-emerald-400 shrink-0 mt-0.5" />
            <div>
              <p className="text-xs font-semibold text-emerald-300">Already running as an installed app</p>
              <p className="text-xs text-zinc-400 mt-1">
                ControlPlane is launched in standalone PWA mode. You can enable push notifications under System &amp; Settings.
              </p>
            </div>
          </div>
        ) : isIos ? (
          <div className="space-y-3">
            <p className="text-xs text-zinc-300 leading-relaxed">
              On iPhone and iPad, install ControlPlane from <strong>Safari</strong> to enable standalone mode and Web Push notifications:
            </p>
            <ol className="space-y-2.5 text-xs text-zinc-200">
              <li className="flex items-start gap-3 p-3 rounded-lg bg-zinc-950/60 border border-zinc-800">
                <span className="h-5 w-5 rounded-full bg-sky-500/20 text-sky-400 font-semibold flex items-center justify-center shrink-0 text-[11px]">
                  1
                </span>
                <div className="flex items-center gap-1.5 flex-wrap">
                  <span>Tap the</span>
                  <span className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-zinc-800 text-sky-400 font-medium">
                    <Share className="h-3.5 w-3.5" /> Share
                  </span>
                  <span>button in Safari&apos;s toolbar.</span>
                </div>
              </li>
              <li className="flex items-start gap-3 p-3 rounded-lg bg-zinc-950/60 border border-zinc-800">
                <span className="h-5 w-5 rounded-full bg-sky-500/20 text-sky-400 font-semibold flex items-center justify-center shrink-0 text-[11px]">
                  2
                </span>
                <div className="flex items-center gap-1.5 flex-wrap">
                  <span>Scroll down and tap</span>
                  <span className="inline-flex items-center gap-1 px-1.5 py-0.5 rounded bg-zinc-800 text-zinc-100 font-medium">
                    <PlusSquare className="h-3.5 w-3.5" /> Add to Home Screen
                  </span>
                  <span>.</span>
                </div>
              </li>
              <li className="flex items-start gap-3 p-3 rounded-lg bg-zinc-950/60 border border-zinc-800">
                <span className="h-5 w-5 rounded-full bg-sky-500/20 text-sky-400 font-semibold flex items-center justify-center shrink-0 text-[11px]">
                  3
                </span>
                <span>
                  Open <strong>ControlPlane</strong> from your Home Screen, then enable push alerts in <strong>Settings &rarr; App &amp; Notifications</strong>.
                </span>
              </li>
            </ol>
          </div>
        ) : canPromptInstall ? (
          <div className="space-y-4">
            <p className="text-xs text-zinc-300 leading-relaxed">
              Install ControlPlane directly onto your device for instant launch, home-screen shortcuts, and lock-screen workflow notifications.
            </p>
            <Button
              type="button"
              onClick={() => {
                void promptInstall()
              }}
              className="w-full min-h-[44px] bg-sky-500 hover:bg-sky-400 text-zinc-950 font-semibold"
            >
              <Download className="h-4 w-4" />
              <span>Install ControlPlane Now</span>
            </Button>
          </div>
        ) : (
          <div className="space-y-3 text-xs text-zinc-300 leading-relaxed">
            <p>
              Use your browser&apos;s menu to install ControlPlane on this device:
            </p>
            <div className="p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 space-y-1.5 text-zinc-400">
              <p><strong className="text-zinc-200">Android Chrome:</strong> Open the <strong>&#8942;</strong> menu and tap <strong>Add to Home screen</strong> or <strong>Install app</strong>.</p>
              <p><strong className="text-zinc-200">Desktop Chrome / Edge:</strong> Click the install icon in the address bar.</p>
              <p className="text-[11px] text-zinc-500 pt-1">Note: PWA installation requires serving ControlPlane over HTTPS (or localhost).</p>
            </div>
          </div>
        )}
      </DialogBody>

      <DialogFooter>
        <Button type="button" variant="outline" size="sm" onClick={closeInstallModal} className="min-h-[44px] sm:min-h-[32px]">
          Close
        </Button>
      </DialogFooter>
    </Dialog>
  )
}
