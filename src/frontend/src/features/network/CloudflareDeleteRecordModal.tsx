import { useState } from 'react'
import { Trash2, AlertTriangle } from 'lucide-react'
import { Dialog, DialogHeader, DialogTitle, DialogDescription, DialogBody, DialogFooter } from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { useDeleteCloudflareDnsRecord } from './useCloudflare'
import type { CloudflareDnsRecordDto } from '../../api/cloudflare'

interface CloudflareDeleteRecordModalProps {
  open: boolean
  onClose: () => void
  zoneId: string
  record: CloudflareDnsRecordDto | null
  onDeleted?: (msg: string) => void
}

export function CloudflareDeleteRecordModal({
  open,
  onClose,
  zoneId,
  record,
  onDeleted,
}: CloudflareDeleteRecordModalProps) {
  const [errorMsg, setErrorMsg] = useState<string | null>(null)
  const deleteMutation = useDeleteCloudflareDnsRecord()

  if (!record) return null

  const handleConfirm = async () => {
    setErrorMsg(null)
    try {
      await deleteMutation.mutateAsync({ zoneId, recordId: record.id })
      onDeleted?.(`Deleted ${record.type} record ${record.name}.`)
      onClose()
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Failed to delete DNS record.')
    }
  }

  return (
    <Dialog open={open} onClose={onClose}>
      <DialogHeader onClose={onClose}>
        <div className="flex items-center gap-2 text-rose-400">
          <AlertTriangle className="h-4 w-4" />
          <DialogTitle>Delete DNS Record</DialogTitle>
        </div>
        <DialogDescription>
          A pre-change snapshot will be recorded before deleting this record from Cloudflare.
        </DialogDescription>
      </DialogHeader>

      <DialogBody className="space-y-3">
        <div className="p-3 rounded-lg bg-zinc-950/80 border border-zinc-800 space-y-1 text-xs">
          <div><span className="text-zinc-500">Type:</span> <span className="font-mono text-zinc-200">{record.type}</span></div>
          <div><span className="text-zinc-500">Name:</span> <span className="font-mono text-zinc-100">{record.name}</span></div>
          <div><span className="text-zinc-500">Content:</span> <span className="font-mono text-zinc-300 break-all">{record.content}</span></div>
        </div>
        {errorMsg && (
          <div className="p-3 rounded-lg bg-rose-950/30 border border-rose-800/50 text-xs text-rose-300">
            {errorMsg}
          </div>
        )}
      </DialogBody>

      <DialogFooter>
        <Button type="button" variant="outline" size="sm" className="min-h-[44px] md:min-h-0" onClick={onClose}>
          Cancel
        </Button>
        <Button
          type="button"
          size="sm"
          className="bg-rose-600 hover:bg-rose-500 text-white min-h-[44px] md:min-h-0 gap-1.5"
          onClick={handleConfirm}
          disabled={deleteMutation.isPending}
        >
          <Trash2 className="h-3.5 w-3.5" />
          {deleteMutation.isPending ? 'Deleting...' : 'Delete Record'}
        </Button>
      </DialogFooter>
    </Dialog>
  )
}
