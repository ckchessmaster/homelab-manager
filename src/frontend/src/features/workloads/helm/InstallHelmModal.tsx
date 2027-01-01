import React, { useState, useEffect, useRef } from 'react'
import {
  Package,
  Loader2,
  AlertTriangle,
  CheckCircle2,
  Sliders,
  FileCode,
  Globe,
  Tag,
  KeyRound,
  RefreshCw,
  History,
  BookOpen,
  Lock,
  Eye,
  EyeOff,
} from 'lucide-react'
import {
  Dialog,
  DialogHeader,
  DialogTitle,
  DialogBody,
  DialogFooter,
} from '../../../components/ui/dialog'
import { Button } from '../../../components/ui/button'
import { Input } from '../../../components/ui/input'
import { useInstallHelmRelease, useHelmCatalog } from './useHelm'
import { useSecrets } from '../useKubernetesResources'
import { CreateResourceModal } from '../CreateResourceModal'
import { getHelmReleaseDetail, type InstallHelmReleasePayload, type HelmReleaseAuth } from '../../../api/helm'

interface InstallHelmModalProps {
  open: boolean
  onClose: () => void
  clusterId: string
  availableNamespaces?: string[]
  initialData?: Partial<InstallHelmReleasePayload> | null
  /** Persisted registry auth (from the release summary/detail) to pre-select the auth section. */
  initialAuth?: HelmReleaseAuth | null
  onSuccess?: (releaseName: string) => void
}

const EMPTY_NAMESPACES: string[] = []

const RESET_NOTICE =
  "Values cleared — saving will reset this release to chart defaults (--reset-values). Check 'Reuse existing release values' under Advanced to keep current cluster values instead."

export function InstallHelmModal({
  open,
  onClose,
  clusterId,
  availableNamespaces = EMPTY_NAMESPACES,
  initialData,
  initialAuth,
  onSuccess,
}: InstallHelmModalProps) {
  const [releaseName, setReleaseName] = useState('')
  const [namespace, setNamespace] = useState('default')
  const [chartName, setChartName] = useState('')
  const [repoUrl, setRepoUrl] = useState('')
  const [version, setVersion] = useState('')
  const [valuesYaml, setValuesYaml] = useState('')
  const [reuseValues, setReuseValues] = useState(false)
  const [resetValues, setResetValues] = useState(false)
  const [showAdvanced, setShowAdvanced] = useState(false)
  const [wait, setWait] = useState(false)
  const [timeoutSeconds, setTimeoutSeconds] = useState(300)
  const [authType, setAuthType] = useState<'none' | 'credentials' | 'secret'>('none')
  const [registryUsername, setRegistryUsername] = useState('')
  const [registryPassword, setRegistryPassword] = useState('')
  const [registrySecretName, setRegistrySecretName] = useState('')
  const [hasSavedCredentials, setHasSavedCredentials] = useState(false)
  const [showAuthSection, setShowAuthSection] = useState(false)
  const [authPrompt, setAuthPrompt] = useState<string | null>(null)
  const [showPassword, setShowPassword] = useState(false)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const [infoMessage, setInfoMessage] = useState<string | null>(null)
  const [isReloadingLiveValues, setIsReloadingLiveValues] = useState(false)
  const [isCreateSecretOpen, setIsCreateSecretOpen] = useState(false)
  const [autoResetFromClear, setAutoResetFromClear] = useState(false)

  // Tracks whether the user has touched the values textarea since the modal opened,
  // so a late live-values fetch can never overwrite (or resurrect) user edits/clears.
  const hasEditedValuesRef = useRef(false)
  // Tracks whether the user has touched any registry-auth input, so a late detail
  // fetch can never overwrite (or reset) the user's auth selection.
  const hasEditedAuthRef = useRef(false)

  // Latest-prop refs: the reset effect below keys ONLY on primitive identity so that
  // background list refetches (new initialData / availableNamespaces object references)
  // can never wipe user edits, auth selection, or error banners while the modal is open.
  const initialDataRef = useRef(initialData)
  initialDataRef.current = initialData
  const availableNamespacesRef = useRef(availableNamespaces)
  availableNamespacesRef.current = availableNamespaces
  const initialAuthRef = useRef(initialAuth)
  initialAuthRef.current = initialAuth

  const isUpgrade = Boolean(initialData?.releaseName && initialData?.chartName)
  const { data: catalog = [] } = useHelmCatalog()
  const { data: clusterSecrets = [] } = useSecrets(clusterId, namespace)
  const installMutation = useInstallHelmRelease(clusterId)

  // Primitive identity keys for the reset effect (see Pre-PR checklist: never key
  // modal initialization on object/array references).
  const initRelKey = initialData?.releaseName || ''
  const initNsKey = initialData?.namespace || ''
  const initChartKey = initialData?.chartName || ''
  // NOTE: initialAuth is deliberately NOT part of the full-reset identity keys below — a
  // changed binding while the modal is open is applied by the separate auth-sync effect
  // (which never wipes values, banners, or the auth prompt).

  const markAuthEdited = () => {
    hasEditedAuthRef.current = true
  }

  // Applies a server-provided (masked) auth binding to the auth section when the
  // user has not touched any auth input yet.
  const hydrateAuthFromDetail = (auth: HelmReleaseAuth | null | undefined) => {
    if (!auth || auth.authType === 'none') return
    if (auth.authType === 'secret' && auth.registrySecretName) {
      setAuthType('secret')
      setRegistrySecretName(auth.registrySecretName)
      setShowAuthSection(true)
    } else if (auth.authType === 'credentials') {
      setAuthType('credentials')
      if (auth.registryUsername) setRegistryUsername(auth.registryUsername)
      setHasSavedCredentials(Boolean(auth.hasRegistryCredentials))
      setShowAuthSection(true)
    }
  }

  useEffect(() => {
    if (!open) return

    hasEditedValuesRef.current = false
    hasEditedAuthRef.current = false
    setAutoResetFromClear(false)
    setAuthPrompt(null)

    const data = initialDataRef.current
    const namespaces = availableNamespacesRef.current
    const savedAuth = initialAuthRef.current

    const initRel = data?.releaseName || ''
    const initNs = data?.namespace || namespaces[0] || 'default'
    const initChart = data?.chartName || ''
    const fallbackRepo =
      data?.repoUrl ||
      (initRel && initNs
        ? localStorage.getItem(`helm_repo_${clusterId}_${initNs}_${initRel}`)
        : null) ||
      ''

    setReleaseName(initRel)
    setNamespace(initNs)
    setChartName(initChart)
    setRepoUrl(fallbackRepo)
    setVersion(data?.version || '')
    setWait(data?.wait || false)
    setTimeoutSeconds(data?.timeoutSeconds || 300)
    setErrorMessage(null)
    setInfoMessage(null)
    setShowAdvanced(false)

    const initialValues = data?.valuesYaml || ''
    setValuesYaml(initialValues)
    setReuseValues(data?.reuseValues ?? (!initialValues && Boolean(initRel)))
    setResetValues(data?.resetValues ?? false)

    // --- Registry auth initialization (persisted binding first, legacy payload fields second) ---
    setRegistryPassword('')
    setShowPassword(false)
    const legacyUser = data?.registryUsername || ''
    const legacyPass = data?.registryPassword || ''
    const legacySecret = data?.registrySecretName || ''

    if (savedAuth?.authType === 'secret' && savedAuth.registrySecretName) {
      setAuthType('secret')
      setRegistrySecretName(savedAuth.registrySecretName)
      setRegistryUsername(legacyUser)
      setHasSavedCredentials(false)
      setShowAuthSection(true)
    } else if (savedAuth?.authType === 'credentials') {
      setAuthType('credentials')
      setRegistryUsername(savedAuth.registryUsername || legacyUser)
      setRegistrySecretName(legacySecret)
      setHasSavedCredentials(Boolean(savedAuth.hasRegistryCredentials))
      setShowAuthSection(true)
    } else if (legacyUser || legacyPass) {
      setAuthType('credentials')
      setRegistryUsername(legacyUser)
      setRegistrySecretName('')
      setHasSavedCredentials(false)
      setShowAuthSection(true)
    } else if (legacySecret) {
      setAuthType('secret')
      setRegistrySecretName(legacySecret)
      setRegistryUsername('')
      setHasSavedCredentials(false)
      setShowAuthSection(true)
    } else {
      setAuthType('none')
      setRegistryUsername('')
      setRegistrySecretName('')
      setHasSavedCredentials(false)
      setShowAuthSection(false)
    }

    // Live cluster state is always the source of truth when opening an upgrade
    // without values: never auto-fill from the helm_values_... localStorage backup
    // (the explicit "Restore Backup" button remains available for intentional
    // recovery). The fetch is cancelled on close and skipped if the user already
    // edited the textarea so a late response can never resurrect stale values.
    // Auth hydration is guarded independently by hasEditedAuthRef.
    if (initRel && initNs && !initialValues) {
      let cancelled = false
      getHelmReleaseDetail(clusterId, initNs, initRel)
        .then((detail) => {
          if (cancelled) return
          if (!hasEditedValuesRef.current) {
            if (detail.valuesYaml) {
              setValuesYaml(detail.valuesYaml)
              setInfoMessage('Loaded live custom values from cluster.')
            } else {
              setInfoMessage('Release has no custom overrides; running on chart defaults.')
            }
          }
          if (!hasEditedAuthRef.current) {
            hydrateAuthFromDetail(detail.registryAuth)
          }
        })
        .catch(() => {})
      return () => {
        cancelled = true
      }
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open, clusterId, initRelKey, initNsKey, initChartKey])

  // Sync persisted-auth changes coming from the parent (e.g. a background refetch updating
  // the release's binding) into the auth section — only while the user has not touched any
  // auth input. This must NEVER go through the full modal reset above, which would wipe
  // valuesYaml, repoUrl, version, the error/info banners, and the auth prompt.
  useEffect(() => {
    if (!open || hasEditedAuthRef.current) return
    if (initialAuth?.authType === 'secret' && initialAuth.registrySecretName) {
      setAuthType('secret')
      setRegistrySecretName(initialAuth.registrySecretName)
      setHasSavedCredentials(false)
      setShowAuthSection(true)
    } else if (initialAuth?.authType === 'credentials') {
      setAuthType('credentials')
      setRegistryUsername(initialAuth.registryUsername || '')
      setHasSavedCredentials(Boolean(initialAuth.hasRegistryCredentials))
      setShowAuthSection(true)
    }
    // 'none'/null: leave the current auth state alone — the reset effect already initialized
    // from initialAuth when the modal opened, and legacy initialData fields may carry explicit
    // credentials the user expects to see.
  }, [open, initialAuth])

  const trimmedRelease = releaseName.trim()
  const trimmedChart = chartName.trim()
  const trimmedNs = namespace.trim()
  const isValid = trimmedRelease.length > 0 && trimmedChart.length > 0 && trimmedNs.length > 0

  const localBackupKey = `helm_values_${clusterId}_${trimmedNs}_${trimmedRelease}`
  const hasLocalBackup = Boolean(trimmedRelease && trimmedNs && localStorage.getItem(localBackupKey))

  const catalogList = Array.isArray(catalog) ? catalog : []
  const trimmedRepo = repoUrl.trim().replace(/\/+$/, '').toLowerCase()
  const matchingCatalogItem = catalogList.find((c) => {
    const catalogRepo = (c.repoUrl || '').trim().replace(/\/+$/, '').toLowerCase()
    if (trimmedRepo) {
      return (
        catalogRepo === trimmedRepo &&
        (c.chartName.toLowerCase() === trimmedChart.toLowerCase() ||
          c.id.toLowerCase() === trimmedChart.toLowerCase())
      )
    }
    return (
      c.chartName.toLowerCase() === trimmedChart.toLowerCase() ||
      c.id.toLowerCase() === trimmedChart.toLowerCase()
    )
  })

  // Applies non-empty YAML loaded from an explicit user action (reload live, restore
  // backup, catalog template): marks the textarea as user-edited and drops any
  // auto-enabled --reset-values so the loaded values do not carry a stale reset flag.
  const applyLoadedValues = (yaml: string, message: string) => {
    hasEditedValuesRef.current = true
    setValuesYaml(yaml)
    if (autoResetFromClear) {
      setResetValues(false)
      setAutoResetFromClear(false)
    }
    setInfoMessage(message)
  }

  const handleClearValues = () => {
    hasEditedValuesRef.current = true
    setValuesYaml('')
    if (isUpgrade) {
      setResetValues(true)
      setReuseValues(false)
      setAutoResetFromClear(true)
      setInfoMessage(RESET_NOTICE)
    } else {
      setInfoMessage(null)
    }
  }

  const handleReloadLiveValues = async () => {
    if (!trimmedRelease || !trimmedNs) return
    setIsReloadingLiveValues(true)
    setInfoMessage(null)
    setErrorMessage(null)
    try {
      const detail = await getHelmReleaseDetail(clusterId, trimmedNs, trimmedRelease)
      if (detail.valuesYaml) {
        applyLoadedValues(detail.valuesYaml, 'Reloaded live custom values from cluster.')
      } else if (detail.computedValuesYaml) {
        applyLoadedValues(detail.computedValuesYaml, 'No custom values set; loaded full computed values from cluster.')
      } else {
        setInfoMessage('No values found on cluster for this release.')
      }
    } catch (err: any) {
      setErrorMessage(err?.message || 'Failed to fetch live values from cluster.')
    } finally {
      setIsReloadingLiveValues(false)
    }
  }

  const handleRestoreFromBackup = () => {
    const backup = localStorage.getItem(localBackupKey)
    if (backup) {
      applyLoadedValues(backup, 'Restored values from previous deployment session.')
    }
  }

  const handleLoadCatalogTemplate = () => {
    if (matchingCatalogItem?.defaultValuesYaml) {
      applyLoadedValues(matchingCatalogItem.defaultValuesYaml, `Loaded default values template from ${matchingCatalogItem.name}.`)
    }
  }

  const handleInstall = async (e: React.FormEvent) => {
    e.preventDefault()
    if (!isValid || installMutation.isPending) return
    setErrorMessage(null)

    const trimmedUser = registryUsername.trim()
    const trimmedPass = registryPassword.trim()
    const trimmedSecret = registrySecretName.trim()

    // Client-side validation for explicitly selected auth modes.
    if (authType === 'secret' && !trimmedSecret) {
      setShowAuthSection(true)
      setErrorMessage('Select or type a Cluster Secret name for private repository authentication, or switch authentication back to None (Public).')
      return
    }
    if (authType === 'credentials' && !trimmedUser && !trimmedPass && !hasSavedCredentials) {
      setShowAuthSection(true)
      setErrorMessage('Enter a registry username and token/password, or choose a different authentication mode.')
      return
    }

    // Switching back to "None (Public)" explicitly clears any persisted auth binding.
    const hadPersistedAuth = Boolean(initialAuth && initialAuth.authType !== 'none')
    const clearRegistryAuth = authType === 'none' && hadPersistedAuth

    try {
      const result = await installMutation.mutateAsync({
        releaseName: trimmedRelease,
        namespace: trimmedNs,
        chartName: trimmedChart,
        repoUrl: repoUrl.trim() || undefined,
        version: version.trim() || undefined,
        valuesYaml: valuesYaml.trim() || undefined,
        reuseValues: isUpgrade ? reuseValues : undefined,
        resetValues: isUpgrade ? resetValues : undefined,
        createNamespace: true,
        wait,
        timeoutSeconds,
        // Blank password with a saved token: omit it so the backend keeps the existing encrypted token.
        registryUsername: authType === 'credentials' && trimmedUser ? trimmedUser : undefined,
        registryPassword: authType === 'credentials' && trimmedPass ? trimmedPass : undefined,
        registrySecretName: authType === 'secret' ? trimmedSecret : undefined,
        clearRegistryAuth: clearRegistryAuth || undefined,
      })

      if (result.success) {
        if (repoUrl.trim()) {
          localStorage.setItem(`helm_repo_${clusterId}_${trimmedNs}_${trimmedRelease}`, repoUrl.trim())
        }
        if (valuesYaml.trim()) {
          localStorage.setItem(localBackupKey, valuesYaml.trim())
        } else {
          // Saving with empty values removes the stale backup so it can never
          // resurrect old configuration on the next open.
          localStorage.removeItem(localBackupKey)
        }
        onSuccess?.(trimmedRelease)
        onClose()
      } else {
        handleInstallError(result.message || 'Helm chart deployment failed.')
      }
    } catch (err: any) {
      // Never swallow non-400 errors (403/500/network): always surface the full message.
      handleInstallError(err?.message || 'Failed to deploy Helm chart.')
    }
  }

  // Shows the full error and, when the registry rejected authentication, auto-expands
  // the auth section with a short prompt — without clearing the error banner.
  const handleInstallError = (message: string) => {
    setErrorMessage(message)
    const lower = message.toLowerCase()
    if (
      lower.includes('401') ||
      lower.includes('unauthorized') ||
      lower.includes('authentication required') ||
      lower.includes('authentication failed')
    ) {
      setShowAuthSection(true)
      setAuthPrompt(
        'The registry rejected this release. Select the Cluster Secret or credentials to use, then save again.'
      )
    }
  }

  return (
    <>
      <Dialog open={open} onClose={onClose} maxWidth="xl">
      <DialogHeader>
        <div className="flex items-center gap-2">
          <div className="p-2 rounded-lg bg-indigo-500/10 border border-indigo-500/20 text-indigo-400">
            <Package className="w-5 h-5" />
          </div>
          <div>
            <DialogTitle>
              {isUpgrade ? `Configure / Upgrade Release: ${releaseName}` : 'Deploy Helm Release'}
            </DialogTitle>
            <p className="text-xs text-zinc-400">
              {isUpgrade
                ? `Update configuration or upgrade Helm chart in namespace '${namespace}' on cluster `
                : 'Install or upgrade a Helm chart on cluster '}
              <span className="font-semibold text-zinc-300">{clusterId}</span>
            </p>
          </div>
        </div>
      </DialogHeader>

      <form onSubmit={handleInstall}>
        <DialogBody className="space-y-4 max-h-[70vh] overflow-y-auto pr-1">
          {errorMessage && (
            <div className="p-3 bg-red-950/40 border border-red-800/60 rounded-lg space-y-2 text-xs text-red-300">
              <div className="flex items-start gap-2">
                <AlertTriangle className="w-4 h-4 text-red-400 shrink-0 mt-0.5" />
                <div className="font-semibold text-red-200">Helm Deployment Failed</div>
              </div>
              <div className="font-mono text-[11px] bg-black/40 p-2.5 rounded border border-red-900/50 whitespace-pre-wrap break-all max-h-48 overflow-y-auto text-red-300">
                {errorMessage}
              </div>
              {(errorMessage.includes('DeadlineExceeded') || errorMessage.includes('failed pre-install')) && (
                <div className="text-[11px] text-zinc-400 bg-zinc-900/80 p-2.5 rounded border border-zinc-800 space-y-1">
                  <div className="font-medium text-amber-400 flex items-center gap-1.5">
                    <span>💡 Troubleshooting Hook Job Failures:</span>
                  </div>
                  <ul className="list-disc list-inside space-y-0.5 text-zinc-300">
                    <li>Confirm database connectivity & credentials in target namespace <code className="text-zinc-200 font-mono">{namespace}</code></li>
                    <li>Ensure required secrets (masterkey, db credentials) are properly mapped in Custom Values</li>
                    <li>Before retrying, delete the failed job: <code className="text-indigo-300 font-mono select-all">kubectl delete job &lt;job-name&gt; -n {namespace}</code></li>
                  </ul>
                </div>
              )}
            </div>
          )}

          <div className="grid grid-cols-1 md:grid-cols-2 gap-4">
            {/* Release Name */}
            <div>
              <label className="text-xs font-medium text-zinc-300 mb-1.5 flex items-center justify-between">
                <span>
                  Release Name <span className="text-red-400">*</span>
                </span>
                {isUpgrade && (
                  <span className="text-[10px] text-zinc-500 flex items-center gap-1 font-normal">
                    <Lock className="w-2.5 h-2.5" /> Locked
                  </span>
                )}
              </label>
              <Input
                placeholder="e.g. ingress-nginx"
                value={releaseName}
                onChange={(e) => setReleaseName(e.target.value)}
                required
                disabled={isUpgrade}
                className={`bg-zinc-900 border-zinc-700 text-zinc-100 ${
                  isUpgrade ? 'opacity-70 cursor-not-allowed bg-zinc-900/60' : ''
                }`}
              />
            </div>

            {/* Target Namespace */}
            <div>
              <label className="text-xs font-medium text-zinc-300 mb-1.5 flex items-center justify-between">
                <span>
                  Target Namespace <span className="text-red-400">*</span>
                </span>
                {isUpgrade && (
                  <span className="text-[10px] text-zinc-500 flex items-center gap-1 font-normal">
                    <Lock className="w-2.5 h-2.5" /> Locked
                  </span>
                )}
              </label>
              <Input
                placeholder="e.g. default, ingress-nginx"
                value={namespace}
                onChange={(e) => setNamespace(e.target.value)}
                required
                disabled={isUpgrade}
                className={`bg-zinc-900 border-zinc-700 text-zinc-100 ${
                  isUpgrade ? 'opacity-70 cursor-not-allowed bg-zinc-900/60' : ''
                }`}
              />
              {!isUpgrade && (
                <p className="text-[10px] text-zinc-500 mt-1">Created automatically if not already present.</p>
              )}
            </div>
          </div>

          {/* Prerequisite Helper */}
          <div className="flex items-center justify-between p-2.5 rounded-lg bg-purple-950/20 border border-purple-800/40 text-xs">
            <div className="flex items-center gap-2 text-purple-300">
              <KeyRound className="w-3.5 h-3.5 shrink-0" />
              <span>Need prerequisite secrets (database passwords, API tokens, TLS certs)?</span>
            </div>
            <button
              type="button"
              onClick={() => setIsCreateSecretOpen(true)}
              className="text-[11px] font-semibold text-purple-300 hover:text-white px-2 py-0.5 rounded bg-purple-950/50 hover:bg-purple-900/60 border border-purple-700/60 transition-colors cursor-pointer"
            >
              + Create Secret
            </button>
          </div>

          <div className="grid grid-cols-1 md:grid-cols-3 gap-4">
            {/* Chart Name */}
            <div className="md:col-span-2">
              <label className="block text-xs font-medium text-zinc-300 mb-1.5">
                Chart Name / Reference <span className="text-red-400">*</span>
              </label>
              <div className="relative">
                <Input
                  placeholder="e.g. ingress-nginx, cert-manager"
                  value={chartName}
                  onChange={(e) => setChartName(e.target.value)}
                  required
                  className="bg-zinc-900 border-zinc-700 text-zinc-100 pl-8"
                />
                <Tag className="w-3.5 h-3.5 text-zinc-400 absolute left-2.5 top-3" />
              </div>
            </div>

            {/* Version */}
            <div>
              <label className="block text-xs font-medium text-zinc-300 mb-1.5">
                Chart Version <span className="text-zinc-500">(optional)</span>
              </label>
              <Input
                placeholder="Latest"
                value={version}
                onChange={(e) => setVersion(e.target.value)}
                className="bg-zinc-900 border-zinc-700 text-zinc-100"
              />
            </div>
          </div>

          {/* Repository URL */}
          <div>
            <label className="block text-xs font-medium text-zinc-300 mb-1.5">
              Repository URL <span className="text-zinc-500">(optional if using OCI or packaged chart)</span>
            </label>
            <div className="relative">
              <Input
                placeholder="e.g. https://kubernetes.github.io/ingress-nginx"
                value={repoUrl}
                onChange={(e) => setRepoUrl(e.target.value)}
                className="bg-zinc-900 border-zinc-700 text-zinc-100 pl-8"
              />
              <Globe className="w-3.5 h-3.5 text-zinc-400 absolute left-2.5 top-3" />
            </div>
          </div>

          {/* Private Repository & Registry Authentication */}
          <div className="rounded-lg border border-zinc-800 bg-zinc-900/40 p-3 space-y-3">
            <div className="flex items-center justify-between">
              <div className="flex items-center gap-2">
                <Lock className="w-3.5 h-3.5 text-indigo-400" />
                <span className="text-xs font-medium text-zinc-200">
                  Private Repository & Registry Authentication
                </span>
                <span className="text-[10px] text-zinc-500 font-normal">
                  {authType === 'credentials'
                    ? hasSavedCredentials && !registryPassword.trim()
                      ? `(Saved credentials: ${registryUsername.trim() || 'token'})`
                      : '(Username & Token active)'
                    : authType === 'secret'
                    ? `(Secret: ${registrySecretName || 'selected'})`
                    : '(Optional)'}
                </span>
              </div>
              <button
                type="button"
                onClick={() => setShowAuthSection(!showAuthSection)}
                className="text-[11px] text-indigo-400 hover:text-indigo-300 font-medium transition-colors cursor-pointer"
              >
                {showAuthSection ? 'Hide' : authType !== 'none' ? 'Configured' : 'Configure'}
              </button>
            </div>

            {showAuthSection && (
              <div className="space-y-3 pt-2 border-t border-zinc-800/80">
                {authPrompt && (
                  <div className="text-[11px] text-amber-300 bg-amber-950/30 border border-amber-800/40 rounded p-2">
                    🔒 {authPrompt}
                  </div>
                )}

                <div className="flex flex-wrap items-center gap-4 text-xs">
                  <label className="flex items-center gap-1.5 cursor-pointer text-zinc-300">
                    <input
                      type="radio"
                      name="helm-auth-type"
                      checked={authType === 'none'}
                      onChange={() => { markAuthEdited(); setAuthType('none') }}
                      className="text-indigo-600 focus:ring-indigo-500 bg-zinc-900 border-zinc-700"
                    />
                    <span>None (Public)</span>
                  </label>

                  <label className="flex items-center gap-1.5 cursor-pointer text-zinc-300">
                    <input
                      type="radio"
                      name="helm-auth-type"
                      checked={authType === 'credentials'}
                      onChange={() => { markAuthEdited(); setAuthType('credentials') }}
                      className="text-indigo-600 focus:ring-indigo-500 bg-zinc-900 border-zinc-700"
                    />
                    <span>Username & Token / Password</span>
                  </label>

                  <label className="flex items-center gap-1.5 cursor-pointer text-zinc-300">
                    <input
                      type="radio"
                      name="helm-auth-type"
                      checked={authType === 'secret'}
                      onChange={() => { markAuthEdited(); setAuthType('secret') }}
                      className="text-indigo-600 focus:ring-indigo-500 bg-zinc-900 border-zinc-700"
                    />
                    <span>Cluster Secret</span>
                  </label>
                </div>

                {authType === 'credentials' && (
                  <div className="space-y-2.5 bg-zinc-950/60 p-2.5 rounded border border-zinc-800/80">
                    <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
                      <div>
                        <label className="block text-[11px] font-medium text-zinc-300 mb-1">
                          Registry / Repo Username
                        </label>
                        <Input
                          placeholder="e.g. ckchessmaster or GitHub username"
                          value={registryUsername}
                          onChange={(e) => { markAuthEdited(); setRegistryUsername(e.target.value) }}
                          className="bg-zinc-900 border-zinc-700 text-zinc-100 text-xs"
                        />
                      </div>

                      <div>
                        <label className="text-[11px] font-medium text-zinc-300 mb-1 flex items-center justify-between">
                          <span>Token / Password</span>
                          <button
                            type="button"
                            onClick={() => setShowPassword(!showPassword)}
                            className="text-[10px] text-zinc-400 hover:text-zinc-200 flex items-center gap-1 cursor-pointer"
                          >
                            {showPassword ? <EyeOff className="w-3 h-3" /> : <Eye className="w-3 h-3" />}
                            <span>{showPassword ? 'Hide' : 'Show'}</span>
                          </button>
                        </label>
                        <Input
                          type={showPassword ? 'text' : 'password'}
                          placeholder={hasSavedCredentials ? 'Leave blank to keep the saved token' : 'e.g. GitHub PAT (classic) with read:packages'}
                          value={registryPassword}
                          onChange={(e) => { markAuthEdited(); setRegistryPassword(e.target.value) }}
                          className="bg-zinc-900 border-zinc-700 text-zinc-100 text-xs font-mono"
                        />
                      </div>
                    </div>

                    {hasSavedCredentials && (
                      <p className="text-[10px] text-emerald-400/90 leading-normal">
                        🔓 Saved token is active — leave blank to keep the existing token, or enter a new one to replace it.
                      </p>
                    )}

                    <p className="text-[10px] text-zinc-400 leading-normal">
                      💡 For private GitHub Container Registry (<code className="text-zinc-300 font-mono">ghcr.io</code>) charts, provide your GitHub username and a Personal Access Token with <code className="text-indigo-300 font-mono">read:packages</code> scope.
                    </p>
                  </div>
                )}

                {authType === 'secret' && (
                  <div className="space-y-2 bg-zinc-950/60 p-2.5 rounded border border-zinc-800/80">
                    <label className="block text-[11px] font-medium text-zinc-300 mb-1">
                      Target Secret Name
                    </label>
                    <div className="flex gap-2">
                      <select
                        value={registrySecretName}
                        onChange={(e) => { markAuthEdited(); setRegistrySecretName(e.target.value) }}
                        className="flex-1 bg-zinc-900 border border-zinc-700 rounded-md px-3 py-1.5 text-xs text-zinc-100 focus:outline-none focus:ring-1 focus:ring-indigo-500"
                      >
                        <option value="">-- Select an existing Secret --</option>
                        {clusterSecrets.map((s: any) => (
                          <option key={s.name} value={s.name}>
                            {s.name} ({s.type || 'Secret'})
                          </option>
                        ))}
                      </select>
                      <Input
                        placeholder="Or type secret name"
                        value={registrySecretName}
                        onChange={(e) => { markAuthEdited(); setRegistrySecretName(e.target.value) }}
                        className="w-48 bg-zinc-900 border-zinc-700 text-zinc-100 text-xs"
                      />
                    </div>
                    <p className="text-[10px] text-zinc-400">
                      Uses authentication data from a Kubernetes Secret in namespace <code className="text-zinc-300 font-mono">{namespace}</code> (such as <code className="text-zinc-300 font-mono">kubernetes.io/dockerconfigjson</code>). The selection is persisted for this release and resolved live on every update check and upgrade.
                    </p>
                  </div>
                )}
              </div>
            )}
          </div>

          {/* Custom Values YAML */}
          <div>
            <div className="flex flex-col sm:flex-row sm:items-center justify-between gap-1.5 mb-1.5">
              <label className="text-xs font-medium text-zinc-300 flex items-center gap-1.5">
                <FileCode className="w-3.5 h-3.5 text-indigo-400" />
                Custom Values (YAML)
              </label>

              {/* Action Toolbar */}
              <div className="flex items-center gap-1.5 flex-wrap">
                {isUpgrade && (
                  <button
                    type="button"
                    disabled={isReloadingLiveValues}
                    onClick={handleReloadLiveValues}
                    className="text-[11px] text-indigo-400 hover:text-indigo-300 bg-indigo-950/40 hover:bg-indigo-950/70 border border-indigo-800/50 px-2 py-0.5 rounded flex items-center gap-1 transition-colors cursor-pointer disabled:opacity-50"
                    title="Fetch current live configuration values directly from cluster"
                  >
                    <RefreshCw className={`w-3 h-3 ${isReloadingLiveValues ? 'animate-spin' : ''}`} />
                    <span>Reload Live</span>
                  </button>
                )}

                {hasLocalBackup && (
                  <button
                    type="button"
                    onClick={handleRestoreFromBackup}
                    className="text-[11px] text-amber-400 hover:text-amber-300 bg-amber-950/40 hover:bg-amber-950/70 border border-amber-800/50 px-2 py-0.5 rounded flex items-center gap-1 transition-colors cursor-pointer"
                    title="Restore values from previous session saved in browser storage"
                  >
                    <History className="w-3 h-3" />
                    <span>Restore Backup</span>
                  </button>
                )}

                {matchingCatalogItem?.defaultValuesYaml && (
                  <button
                    type="button"
                    onClick={handleLoadCatalogTemplate}
                    className="text-[11px] text-zinc-400 hover:text-zinc-200 bg-zinc-800/60 hover:bg-zinc-800 border border-zinc-700 px-2 py-0.5 rounded flex items-center gap-1 transition-colors cursor-pointer"
                    title="Load starter configuration template from catalog"
                  >
                    <BookOpen className="w-3 h-3" />
                    <span>Load Template</span>
                  </button>
                )}

                {valuesYaml && (
                  <button
                    type="button"
                    onClick={handleClearValues}
                    className="text-[11px] text-zinc-500 hover:text-zinc-300 px-1.5 py-0.5"
                    title="Clear values text"
                  >
                    Clear
                  </button>
                )}
              </div>
            </div>

            {infoMessage && (
              <div
                className={`mb-2 p-2 rounded border text-[11px] flex items-center justify-between ${
                  resetValues && !valuesYaml.trim() && infoMessage === RESET_NOTICE
                    ? 'bg-amber-950/30 border-amber-800/40 text-amber-200'
                    : 'bg-indigo-950/30 border-indigo-800/40 text-indigo-300'
                }`}
              >
                <span>{infoMessage}</span>
                <button
                  type="button"
                  onClick={() => setInfoMessage(null)}
                  className="text-zinc-400 hover:text-zinc-200 text-xs px-1"
                >
                  ✕
                </button>
              </div>
            )}

            <textarea
              rows={8}
              placeholder={`# Custom values override\ncontroller:\n  service:\n    type: LoadBalancer`}
              value={valuesYaml}
              onChange={(e) => {
                const next = e.target.value
                const hadValues = valuesYaml.trim().length > 0
                const isNowEmpty = next.trim().length === 0
                hasEditedValuesRef.current = true
                setValuesYaml(next)

                if (isUpgrade && hadValues && isNowEmpty) {
                  // Deleting all values on an upgrade must reset the release to chart
                  // defaults instead of implicitly reusing the previous values.
                  setResetValues(true)
                  setReuseValues(false)
                  setAutoResetFromClear(true)
                  setInfoMessage(RESET_NOTICE)
                } else if (!isNowEmpty && autoResetFromClear) {
                  setResetValues(false)
                  setAutoResetFromClear(false)
                  setInfoMessage(null)
                } else if (infoMessage) {
                  setInfoMessage(null)
                }
              }}
              className="w-full bg-zinc-950 font-mono text-xs text-zinc-200 border border-zinc-800 rounded-md p-3 focus:outline-none focus:ring-1 focus:ring-indigo-500 leading-relaxed"
            />
          </div>

          {/* Advanced Accordion */}
          <div className="pt-2">
            <button
              type="button"
              onClick={() => setShowAdvanced(!showAdvanced)}
              className="text-xs text-indigo-400 hover:text-indigo-300 flex items-center gap-1 font-medium transition-colors"
            >
              <Sliders className="w-3.5 h-3.5" />
              {showAdvanced ? 'Hide Advanced Options' : 'Show Advanced Options'}
            </button>

            {showAdvanced && (
              <div className="mt-3 p-3 bg-zinc-900/60 border border-zinc-800 rounded-lg space-y-3">
                {isUpgrade && (
                  <>
                    <div className="flex items-start gap-2">
                      <input
                        type="checkbox"
                        id="helm-reuse-values"
                        checked={reuseValues}
                        onChange={(e) => {
                          setReuseValues(e.target.checked)
                          if (e.target.checked) {
                            setResetValues(false)
                            setAutoResetFromClear(false)
                            if (infoMessage === RESET_NOTICE) setInfoMessage(null)
                          }
                        }}
                        className="rounded border-zinc-700 bg-zinc-900 text-indigo-600 focus:ring-indigo-500 w-4 h-4 mt-0.5"
                      />
                      <div>
                        <label htmlFor="helm-reuse-values" className="text-xs text-zinc-300 cursor-pointer font-medium">
                          Reuse existing release values (<code className="text-[11px] text-zinc-400">--reuse-values</code>)
                        </label>
                        <p className="text-[11px] text-zinc-500">
                          Preserves previously configured values from the current release and merges your overrides on top.
                        </p>
                      </div>
                    </div>

                    <div className="flex items-start gap-2">
                      <input
                        type="checkbox"
                        id="helm-reset-values"
                        checked={resetValues}
                        onChange={(e) => {
                          setResetValues(e.target.checked)
                          setAutoResetFromClear(false)
                          if (e.target.checked) {
                            setReuseValues(false)
                          } else if (infoMessage === RESET_NOTICE) {
                            setInfoMessage(null)
                          }
                        }}
                        className="rounded border-zinc-700 bg-zinc-900 text-indigo-600 focus:ring-indigo-500 w-4 h-4 mt-0.5"
                      />
                      <div>
                        <label htmlFor="helm-reset-values" className="text-xs text-zinc-300 cursor-pointer font-medium">
                          Reset values to chart defaults (<code className="text-[11px] text-zinc-400">--reset-values</code>)
                        </label>
                        <p className="text-[11px] text-zinc-500">
                          Resets any previously stored values to the default values present in the chart.
                        </p>
                      </div>
                    </div>
                  </>
                )}

                <div className="flex items-center gap-2">
                  <input
                    type="checkbox"
                    id="helm-wait-checkbox"
                    checked={wait}
                    onChange={(e) => setWait(e.target.checked)}
                    className="rounded border-zinc-700 bg-zinc-900 text-indigo-600 focus:ring-indigo-500 w-4 h-4"
                  />
                  <label htmlFor="helm-wait-checkbox" className="text-xs text-zinc-300 cursor-pointer">
                    Wait for all Pods and PVCs to become Ready before completing (<code className="text-[11px] text-zinc-400">--wait</code>)
                  </label>
                </div>

                <div className="flex items-center gap-3">
                  <label className="text-xs text-zinc-300 whitespace-nowrap">
                    Operation Timeout:
                  </label>
                  <Input
                    type="number"
                    min={30}
                    max={1800}
                    value={timeoutSeconds}
                    onChange={(e) => setTimeoutSeconds(parseInt(e.target.value) || 300)}
                    className="w-24 bg-zinc-900 border-zinc-700 text-zinc-100 text-xs"
                  />
                  <span className="text-xs text-zinc-500">seconds</span>
                </div>
              </div>
            )}
          </div>
        </DialogBody>

        <DialogFooter className="flex items-center justify-between">
          <Button type="button" variant="outline" onClick={onClose}>
            Cancel
          </Button>

          <Button
            type="submit"
            disabled={!isValid || installMutation.isPending}
            className="bg-indigo-600 hover:bg-indigo-500 text-white flex items-center gap-1.5"
          >
            {installMutation.isPending ? (
              <>
                <Loader2 className="w-4 h-4 animate-spin" />
                {isUpgrade ? 'Upgrading Release...' : 'Deploying Chart...'}
              </>
            ) : (
              <>
                <CheckCircle2 className="w-4 h-4" />
                {isUpgrade ? 'Save & Upgrade Release' : 'Deploy Release'}
              </>
            )}
          </Button>
        </DialogFooter>
      </form>
    </Dialog>

    <CreateResourceModal
      open={isCreateSecretOpen}
      onClose={() => setIsCreateSecretOpen(false)}
      initialClusterId={clusterId}
      initialNamespace={namespace || 'default'}
      initialTab="secret"
      availableNamespaces={availableNamespaces}
    />
  </>
  )
}
