import { useState, useEffect } from 'react'
import { ArrowLeft, Boxes, Maximize2, Minimize2, Pencil } from 'lucide-react'
import { Badge } from '../../components/ui/badge'
import { Button } from '../../components/ui/button'
import { Sheet, SheetHeader, SheetTitle } from '../../components/ui/sheet'
import { ResourceDescribeView } from './ResourceDescribeView'
import { useResourceDescribe } from './useWorkloads'
import type { ResourceInspectTarget } from '../../api/workloads'

interface ResourceInfoDrawerProps {
  target: ResourceInspectTarget | null
  isOpen: boolean
  onClose: () => void
  onEdit?: (target: ResourceInspectTarget) => void
}

export function ResourceInfoDrawer({
  target,
  isOpen,
  onClose,
  onEdit,
}: ResourceInfoDrawerProps) {
  const [history, setHistory] = useState<ResourceInspectTarget[]>([])
  const [activeTarget, setActiveTarget] = useState<ResourceInspectTarget | null>(target)
  const [isExpanded, setIsExpanded] = useState(false)

  useEffect(() => {
    setActiveTarget(target)
    setHistory([])
  }, [target, isOpen])

  const describeQuery = useResourceDescribe(activeTarget, isOpen && Boolean(activeTarget))

  const handleNavigate = (next: ResourceInspectTarget) => {
    if (activeTarget) {
      setHistory((prev) => [...prev, activeTarget])
    }
    setActiveTarget(next)
  }

  const handleBack = () => {
    if (history.length === 0) return
    const prevTarget = history[history.length - 1]
    setHistory((prev) => prev.slice(0, -1))
    setActiveTarget(prevTarget)
  }

  const displayKind = describeQuery.data?.kind || activeTarget?.kind || 'Resource'
  const displayName = describeQuery.data?.name || activeTarget?.name || ''
  const displayNs = describeQuery.data?.isClusterScoped
    ? 'Cluster-Scoped'
    : describeQuery.data?.namespace || activeTarget?.namespaceName || 'default'

  return (
    <Sheet
      open={isOpen}
      onClose={onClose}
      width={isExpanded ? 'sm:w-[960px] lg:w-[1120px]' : 'sm:w-[640px]'}
    >
      <SheetHeader onClose={onClose}>
        <div className="flex items-center justify-between gap-2 min-w-0">
          <div className="flex items-center gap-2.5 min-w-0">
            {history.length > 0 && (
              <Button
                size="sm"
                variant="ghost"
                onClick={handleBack}
                className="h-8 px-2 text-zinc-300 hover:text-zinc-100 shrink-0"
                title="Back"
              >
                <ArrowLeft className="h-4 w-4 mr-1" />
                Back
              </Button>
            )}
            <div className="h-8 w-8 rounded-lg bg-sky-500/10 border border-sky-500/20 flex items-center justify-center shrink-0">
              <Boxes className="h-4 w-4 text-sky-400" />
            </div>
            <div className="min-w-0">
              <SheetTitle>{displayName}</SheetTitle>
              <div className="flex flex-wrap items-center gap-1.5 mt-1">
                <Badge className="text-[10px] bg-zinc-800 text-zinc-200 border-zinc-700">
                  {displayKind}
                </Badge>
                <Badge className="text-[10px] bg-zinc-900 text-zinc-400 border-zinc-800">
                  {displayNs}
                </Badge>
              </div>
            </div>
          </div>

          <div className="flex items-center gap-1.5 shrink-0">
            {onEdit && activeTarget && (
              <Button
                size="sm"
                variant="outline"
                onClick={() => onEdit(activeTarget)}
                className="h-8 text-xs"
              >
                <Pencil className="h-3.5 w-3.5 mr-1.5" />
                Edit
              </Button>
            )}
            <Button
              size="sm"
              variant="ghost"
              onClick={() => setIsExpanded((v) => !v)}
              className="hidden sm:inline-flex h-8 w-8 p-0 text-zinc-400 hover:text-zinc-100"
              title={isExpanded ? 'Restore width' : 'Expand width'}
              aria-label={isExpanded ? 'Restore width' : 'Expand width'}
            >
              {isExpanded ? <Minimize2 className="h-4 w-4" /> : <Maximize2 className="h-4 w-4" />}
            </Button>
          </div>
        </div>
      </SheetHeader>

      <div className="flex-1 min-h-0 p-5 overflow-hidden flex flex-col">
        <ResourceDescribeView
          data={describeQuery.data}
          isLoading={describeQuery.isLoading || describeQuery.isFetching}
          isError={describeQuery.isError}
          error={describeQuery.error}
          onRefresh={() => describeQuery.refetch()}
          onNavigateTarget={handleNavigate}
        />
      </div>
    </Sheet>
  )
}
