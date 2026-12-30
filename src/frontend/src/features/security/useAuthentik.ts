import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import {
  createAuthentikDriftRule,
  createOidcApp,
  deleteAuthentikConfig,
  deleteAuthentikDriftRule,
  fetchAuthentikApps,
  fetchAuthentikConfig,
  fetchAuthentikDefaultsOptions,
  fetchAuthentikDriftFindings,
  fetchAuthentikDriftRules,
  fetchAuthentikGroups,
  fetchAuthentikHealth,
  fetchAuthentikProviders,
  patchAuthentikDefaults,
  previewOidcApp,
  saveAuthentikConfig,
  syncAuthentik,
  testAuthentikReadToken,
  testAuthentikWriteToken,
  updateProviderRedirectUris,
  type CreateAuthentikDriftRuleRequest,
} from '../../api/authentik'

export const AUTHENTIK_QUERY_KEY = ['security', 'authentik'] as const

export const authentikKeys = {
  all: AUTHENTIK_QUERY_KEY,
  health: [...AUTHENTIK_QUERY_KEY, 'health'] as const,
  config: [...AUTHENTIK_QUERY_KEY, 'config'] as const,
  apps: [...AUTHENTIK_QUERY_KEY, 'apps'] as const,
  providers: [...AUTHENTIK_QUERY_KEY, 'providers'] as const,
  groups: [...AUTHENTIK_QUERY_KEY, 'groups'] as const,
  driftFindings: [...AUTHENTIK_QUERY_KEY, 'drift-findings'] as const,
  rules: [...AUTHENTIK_QUERY_KEY, 'rules'] as const,
  defaultsOptions: [...AUTHENTIK_QUERY_KEY, 'defaults-options'] as const,
}

// ---------------------------------------------------------------------------
// Queries
// ---------------------------------------------------------------------------

export function useAuthentikHealth() {
  return useQuery({
    queryKey: authentikKeys.health,
    queryFn: fetchAuthentikHealth,
    retry: false,
  })
}

export function useAuthentikConfig() {
  return useQuery({
    queryKey: authentikKeys.config,
    queryFn: fetchAuthentikConfig,
    retry: false,
  })
}

export function useAuthentikApps() {
  return useQuery({
    queryKey: authentikKeys.apps,
    queryFn: fetchAuthentikApps,
    retry: false,
  })
}

export function useAuthentikProviders() {
  return useQuery({
    queryKey: authentikKeys.providers,
    queryFn: fetchAuthentikProviders,
    retry: false,
  })
}

/** Live Authentik groups list; only fetched while the OIDC wizard is open. */
export function useAuthentikGroups(enabled: boolean) {
  return useQuery({
    queryKey: authentikKeys.groups,
    queryFn: fetchAuthentikGroups,
    enabled,
    retry: false,
    staleTime: 60_000,
  })
}

export function useAuthentikDriftFindings() {
  return useQuery({
    queryKey: authentikKeys.driftFindings,
    queryFn: fetchAuthentikDriftFindings,
    retry: false,
  })
}

export function useAuthentikDriftRules() {
  return useQuery({
    queryKey: authentikKeys.rules,
    queryFn: fetchAuthentikDriftRules,
    retry: false,
  })
}

/** Flows / signing keys / scope mappings for the saved-defaults dropdowns (Admin). */
export function useAuthentikDefaultsOptions(enabled: boolean) {
  return useQuery({
    queryKey: authentikKeys.defaultsOptions,
    queryFn: fetchAuthentikDefaultsOptions,
    enabled,
    retry: false,
    staleTime: 5 * 60_000,
  })
}

// ---------------------------------------------------------------------------
// Mutations
// ---------------------------------------------------------------------------

export function useSyncAuthentik() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => syncAuthentik(),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.health })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.apps })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.providers })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.driftFindings })
    },
  })
}

export function useSaveAuthentikConfig() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: saveAuthentikConfig,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.config })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.health })
    },
  })
}

export function usePatchAuthentikDefaults() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: patchAuthentikDefaults,
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.config })
    },
  })
}

export function useDeleteAuthentikConfig() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => deleteAuthentikConfig(),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.all })
    },
  })
}

export function useTestAuthentikReadToken() {
  return useMutation({ mutationFn: testAuthentikReadToken })
}

export function useTestAuthentikWriteToken() {
  return useMutation({ mutationFn: testAuthentikWriteToken })
}

export function useCreateAuthentikDriftRule() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (payload: CreateAuthentikDriftRuleRequest) => createAuthentikDriftRule(payload),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.rules })
    },
  })
}

export function useDeleteAuthentikDriftRule() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ id, confirmRemoveProtected }: { id: number; confirmRemoveProtected?: boolean }) =>
      deleteAuthentikDriftRule(id, confirmRemoveProtected),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.rules })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.driftFindings })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.health })
    },
  })
}

export function useUpdateProviderRedirectUris() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({
      providerPk,
      redirectUris,
      confirmProtectedApp,
    }: {
      providerPk: string
      redirectUris: string[]
      confirmProtectedApp?: boolean
    }) => updateProviderRedirectUris(providerPk, { redirectUris, confirmProtectedApp }),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: authentikKeys.providers })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.apps })
    },
  })
}

export function usePreviewOidcApp() {
  return useMutation({ mutationFn: previewOidcApp })
}

export function useCreateOidcApp() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: createOidcApp,
    onSuccess: () => {
      // A newly provisioned app surfaces after the next sync; refresh caches
      // so the apps/providers lists and health tiles are current on close.
      void queryClient.invalidateQueries({ queryKey: authentikKeys.apps })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.providers })
      void queryClient.invalidateQueries({ queryKey: authentikKeys.health })
    },
  })
}