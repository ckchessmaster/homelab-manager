import React, { useState } from 'react'
import { AppSidebar, type NavTab } from './AppSidebar'
import { AppHeader } from './AppHeader'
import { MobileBottomNav } from './MobileBottomNav'
import { Dialog, DialogHeader, DialogTitle, DialogDescription, DialogBody, DialogFooter } from '../ui/dialog'
import { Input } from '../ui/input'
import { Button } from '../ui/button'
import { getApiKey, setApiKey } from '../../api/client'
import { Key } from 'lucide-react'
import { OfflineBanner } from '../../features/pwa/OfflineBanner'
import { PwaUpdateToast } from '../../features/pwa/PwaUpdateToast'
import { InstallAppModal } from '../../features/pwa/InstallAppModal'

interface LayoutProps {
  activeTab: NavTab
  onSelectTab: (tab: NavTab) => void
  totalHosts?: number
  rebootPendingCount?: number
  pendingApprovalCount?: number
  remediationApprovalCount?: number
  onOpenApprovals?: () => void
  children: React.ReactNode
}

export function Layout({
  activeTab,
  onSelectTab,
  totalHosts = 0,
  rebootPendingCount = 0,
  pendingApprovalCount = 0,
  remediationApprovalCount = 0,
  onOpenApprovals,
  children,
}: LayoutProps) {
  const [apiKeyModalOpen, setApiKeyModalOpen] = useState(false)
  const [currentKey, setCurrentKey] = useState(getApiKey())

  const handleSaveApiKey = (e: React.FormEvent) => {
    e.preventDefault()
    setApiKey(currentKey)
    setApiKeyModalOpen(false)
    window.location.reload()
  }

  return (
    <div className="min-h-[100dvh] bg-[#09090b] text-zinc-100 flex">
      {/* Sidebar */}
      <AppSidebar
        activeTab={activeTab}
        onSelectTab={onSelectTab}
        totalHosts={totalHosts}
        rebootPendingCount={rebootPendingCount}
        pendingApprovalCount={pendingApprovalCount}
        remediationApprovalCount={remediationApprovalCount}
      />

      {/* Main Content Area */}
      <div className="flex-1 flex flex-col min-w-0 overflow-x-hidden">
        <AppHeader
          activeTab={activeTab}
          onOpenSettings={() => setApiKeyModalOpen(true)}
          totalHosts={totalHosts}
          rebootPendingCount={rebootPendingCount}
          pendingApprovalCount={pendingApprovalCount}
          onOpenApprovals={onOpenApprovals}
        />

        <OfflineBanner />

        <main className="flex-1 p-3 sm:p-4 md:p-6 pb-20 md:pb-6 overflow-y-auto overflow-x-hidden">
          {children}
        </main>
      </div>

      {/* PWA Update Toast & Install Modal */}
      <PwaUpdateToast />
      <InstallAppModal />

      {/* Mobile Bottom Navigation Bar (<md) */}
      <MobileBottomNav
        activeTab={activeTab}
        onSelectTab={onSelectTab}
        totalHosts={totalHosts}
        rebootPendingCount={rebootPendingCount}
        pendingApprovalCount={pendingApprovalCount}
        onOpenSettings={() => setApiKeyModalOpen(true)}
      />

      {/* API Key Modal */}
      <Dialog open={apiKeyModalOpen} onClose={() => setApiKeyModalOpen(false)}>
        <form onSubmit={handleSaveApiKey}>
          <DialogHeader onClose={() => setApiKeyModalOpen(false)}>
            <div className="flex items-center gap-2">
              <Key className="h-4 w-4 text-emerald-400" />
              <DialogTitle>ControlPlane API Key</DialogTitle>
            </div>
            <DialogDescription>
              Configure the static API authentication key sent in the <code>X-ControlPlane-Key</code> header.
            </DialogDescription>
          </DialogHeader>

          <DialogBody>
            <Input
              label="API Key"
              type="text"
              required
              value={currentKey}
              onChange={(e) => setCurrentKey(e.target.value)}
              helperText="Default development key: dev-secret-key-123"
            />
          </DialogBody>

          <DialogFooter>
            <Button
              type="button"
              variant="outline"
              size="sm"
              onClick={() => setApiKeyModalOpen(false)}
            >
              Cancel
            </Button>
            <Button type="submit" variant="primary" size="sm">
              Save & Reload
            </Button>
          </DialogFooter>
        </form>
      </Dialog>
    </div>
  )
}
