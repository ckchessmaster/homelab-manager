import { useState } from 'react'
import { Server, Layers, Cpu } from 'lucide-react'
import { ProxmoxAdaptersView } from '../adapters/proxmox/ProxmoxAdaptersView'
import { KubernetesAdaptersView } from '../adapters/kubernetes/KubernetesAdaptersView'
import { IdracAdaptersView } from '../adapters/idrac/IdracAdaptersView'

type IntegrationTab = 'proxmox' | 'kubernetes' | 'idrac'

export function IntegrationsSettingsTab() {
  const [activeTab, setActiveTab] = useState<IntegrationTab>('proxmox')

  const tabs: { id: IntegrationTab; label: string; icon: typeof Server }[] = [
    { id: 'proxmox', label: 'Proxmox VE', icon: Server },
    { id: 'kubernetes', label: 'Kubernetes', icon: Layers },
    { id: 'idrac', label: 'BMC / iDRAC', icon: Cpu },
  ]

  return (
    <div className="space-y-6">
      <div className="flex items-center gap-2 border-b border-zinc-800 pb-3 overflow-x-auto">
        {tabs.map((tab) => {
          const Icon = tab.icon
          const isActive = activeTab === tab.id
          return (
            <button
              key={tab.id}
              type="button"
              onClick={() => setActiveTab(tab.id)}
              className={`flex items-center gap-2 px-4 py-2.5 min-h-[44px] md:min-h-0 rounded-xl text-xs font-medium transition-all shrink-0 cursor-pointer border ${
                isActive
                  ? 'bg-zinc-800 text-zinc-100 border-zinc-700/60'
                  : 'text-zinc-400 hover:text-zinc-200 hover:bg-zinc-900/60 border-transparent'
              }`}
            >
              <Icon className={`h-4 w-4 ${isActive ? 'text-sky-400' : 'text-zinc-400'}`} />
              <span>{tab.label}</span>
            </button>
          )
        })}
      </div>

      {activeTab === 'proxmox' && <ProxmoxAdaptersView />}
      {activeTab === 'kubernetes' && <KubernetesAdaptersView />}
      {activeTab === 'idrac' && <IdracAdaptersView />}
    </div>
  )
}
