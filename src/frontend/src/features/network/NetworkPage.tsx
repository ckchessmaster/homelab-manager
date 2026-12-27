import { useState } from 'react'
import { Cloud, Network, Shield, Wifi } from 'lucide-react'
import { NetworkOverviewView } from './NetworkOverviewView'
import { CloudflareView } from './CloudflareView'
import { OPNsenseAdaptersView } from '../adapters/opnsense/OPNsenseAdaptersView'
import { UniFiAdaptersView } from '../adapters/unifi/UniFiAdaptersView'

export type NetworkSubTab = 'overview' | 'cloudflare' | 'opnsense' | 'unifi'

export function NetworkPage() {
  const [activeTab, setActiveTab] = useState<NetworkSubTab>('overview')
  const [cfSearch, setCfSearch] = useState('')

  const tabs: { id: NetworkSubTab; label: string; icon: typeof Network }[] = [
    { id: 'overview', label: 'Overview', icon: Network },
    { id: 'cloudflare', label: 'Cloudflare', icon: Cloud },
    { id: 'opnsense', label: 'OPNsense', icon: Shield },
    { id: 'unifi', label: 'UniFi', icon: Wifi },
  ]

  const handleJumpToFinding = (hostname: string) => {
    setCfSearch(hostname)
    setActiveTab('cloudflare')
  }

  return (
    <div className="space-y-6 w-full max-w-[1700px] mx-auto">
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

      {activeTab === 'overview' && <NetworkOverviewView onSelectFindingHostname={handleJumpToFinding} />}
      {activeTab === 'cloudflare' && <CloudflareView initialSearch={cfSearch} />}
      {activeTab === 'opnsense' && <OPNsenseAdaptersView />}
      {activeTab === 'unifi' && <UniFiAdaptersView />}
    </div>
  )
}
