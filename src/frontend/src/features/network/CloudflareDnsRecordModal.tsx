import { useEffect, useState } from 'react'
import { Globe } from 'lucide-react'
import { Dialog, DialogHeader, DialogTitle, DialogDescription, DialogBody, DialogFooter } from '../../components/ui/dialog'
import { Button } from '../../components/ui/button'
import { Input } from '../../components/ui/input'
import { Select } from '../../components/ui/select'
import {
  CLOUDFLARE_RECORD_TYPES,
  PROXIABLE_RECORD_TYPES,
  type CloudflareDnsRecordDto,
} from '../../api/cloudflare'
import { useCreateCloudflareDnsRecord, useUpdateCloudflareDnsRecord } from './useCloudflare'

interface CloudflareDnsRecordModalProps {
  open: boolean
  onClose: () => void
  zoneId: string
  zoneName: string
  record?: CloudflareDnsRecordDto | null
  onSaved?: (msg: string) => void
}

export function CloudflareDnsRecordModal({
  open,
  onClose,
  zoneId,
  zoneName,
  record,
  onSaved,
}: CloudflareDnsRecordModalProps) {
  const isEditing = Boolean(record)
  const [name, setName] = useState('')
  const [type, setType] = useState<string>('A')
  const [content, setContent] = useState('')
  const [ttl, setTtl] = useState(1)
  const [proxied, setProxied] = useState(false)
  const [priority, setPriority] = useState<string>('')
  const [comment, setComment] = useState('')
  const [errorMsg, setErrorMsg] = useState<string | null>(null)

  const createMutation = useCreateCloudflareDnsRecord()
  const updateMutation = useUpdateCloudflareDnsRecord()

  useEffect(() => {
    if (open) {
      if (record) {
        setName(record.name)
        setType(record.type.toUpperCase())
        setContent(record.content)
        setTtl(record.ttl || 1)
        setProxied(record.proxied)
        setPriority(record.priority != null ? String(record.priority) : '')
        setComment(record.comment || '')
      } else {
        setName('')
        setType('A')
        setContent('')
        setTtl(1)
        setProxied(false)
        setPriority('')
        setComment('')
      }
      setErrorMsg(null)
    }
  }, [open, record])

  const isProxiable = (PROXIABLE_RECORD_TYPES as readonly string[]).includes(type)
  const supportsPriority = type === 'MX' || type === 'SRV'
  const isPending = createMutation.isPending || updateMutation.isPending

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault()
    setErrorMsg(null)

    const payload = {
      name: name.trim(),
      type,
      content: content.trim(),
      ttl: Number(ttl) || 1,
      proxied: isProxiable ? proxied : false,
      priority: supportsPriority && priority.trim() ? Number(priority) : null,
      comment: comment.trim() || null,
    }

    try {
      if (record) {
        await updateMutation.mutateAsync({ zoneId, recordId: record.id, request: payload })
        onSaved?.(`Updated ${type} record ${payload.name}.`)
      } else {
        await createMutation.mutateAsync({ zoneId, request: payload })
        onSaved?.(`Created ${type} record ${payload.name}.`)
      }
      onClose()
    } catch (err) {
      setErrorMsg(err instanceof Error ? err.message : 'Failed to save DNS record.')
    }
  }

  return (
    <Dialog open={open} onClose={onClose}>
      <form onSubmit={handleSubmit}>
        <DialogHeader onClose={onClose}>
          <div className="flex items-center gap-2">
            <Globe className="h-4 w-4 text-sky-400" />
            <DialogTitle>{isEditing ? 'Edit DNS Record' : 'Add DNS Record'}</DialogTitle>
          </div>
          <DialogDescription>
            Zone: <span className="font-mono text-zinc-300">{zoneName}</span>. A pre-change safety snapshot is captured automatically before saving.
          </DialogDescription>
        </DialogHeader>

        <DialogBody className="space-y-4">
          <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
            <div>
              <label className="block text-xs font-medium text-zinc-300 mb-1">Type</label>
              <Select value={type} onChange={(e) => setType(e.target.value)} className="w-full h-10 text-xs">
                {CLOUDFLARE_RECORD_TYPES.map((t) => (
                  <option key={t} value={t}>{t}</option>
                ))}
              </Select>
            </div>
            <div className="sm:col-span-2">
              <Input
                label="Name"
                required
                placeholder={`sub.${zoneName} or @`}
                value={name}
                onChange={(e) => setName(e.target.value)}
              />
            </div>
          </div>

          <Input
            label="Content / Target"
            required
            placeholder={type === 'A' ? '203.0.113.10' : type === 'CNAME' ? `target.${zoneName}` : 'Record value'}
            value={content}
            onChange={(e) => setContent(e.target.value)}
          />

          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <Input
              label="TTL (seconds, 1 = Auto)"
              type="number"
              min={1}
              value={String(ttl)}
              onChange={(e) => setTtl(Number(e.target.value))}
            />
            {supportsPriority && (
              <Input
                label="Priority"
                type="number"
                min={0}
                value={priority}
                onChange={(e) => setPriority(e.target.value)}
              />
            )}
          </div>

          {isProxiable && (
            <label className="flex items-center gap-3 p-3 rounded-lg bg-zinc-950/60 border border-zinc-800 cursor-pointer">
              <input
                type="checkbox"
                checked={proxied}
                onChange={(e) => setProxied(e.target.checked)}
                className="h-4 w-4 accent-orange-500"
              />
              <div>
                <div className="text-xs font-medium text-zinc-100">Proxy through Cloudflare (orange cloud)</div>
                <div className="text-[11px] text-zinc-400">Disable (DNS-only) for UDP/VPN/WireGuard endpoints.</div>
              </div>
            </label>
          )}

          <Input
            label="Comment (optional)"
            placeholder="Notes about this DNS record"
            value={comment}
            onChange={(e) => setComment(e.target.value)}
          />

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
          <Button type="submit" variant="primary" size="sm" className="min-h-[44px] md:min-h-0" disabled={isPending}>
            {isPending ? 'Saving...' : isEditing ? 'Save Changes' : 'Create Record'}
          </Button>
        </DialogFooter>
      </form>
    </Dialog>
  )
}
