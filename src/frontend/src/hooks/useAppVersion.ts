import { useQuery } from '@tanstack/react-query'
import { fetchAppVersion } from '../api/system'
import packageJson from '../../package.json'

export interface AppVersionInfo {
  version: string
  source: 'backend' | 'build'
  label: string
}

/**
 * Resolves the deployed ControlPlane version at runtime from the backend's
 * /api/version endpoint (single source of truth: ControlPlane.Api assembly version).
 * Falls back to the build-time package.json version when the API is unreachable
 * (e.g., frontend-only local development), labeled explicitly as a build version.
 */
export function useAppVersion(): AppVersionInfo {
  const { data } = useQuery({
    queryKey: ['app-version'],
    queryFn: fetchAppVersion,
    staleTime: Infinity,
    retry: false,
  })

  if (data?.version) {
    return { version: data.version, source: 'backend', label: `v${data.version}` }
  }

  return {
    version: packageJson.version,
    source: 'build',
    label: `v${packageJson.version} (build)`,
  }
}
