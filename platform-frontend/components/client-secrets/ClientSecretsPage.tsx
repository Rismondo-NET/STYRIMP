"use client"

import { useState, type FormEvent } from "react"
import { useRouter } from "next/navigation"
import { Copy } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Badge } from "@/components/ui/badge"
import Modal from "@/components/ui/modal"
import { expiryStatus, looksLikeSecretId, secretExpiry } from "@/lib/client-secrets/presentation"
import { CLIENT_SECRET_LABELS, type ClientSecretKey, type ClientSecretsResponse } from "@/types/client-secrets"
import { formatDate, formatDateTime } from "@/lib/datetime"

const actions = { replace: "Replace secret", expiry: "Correct expiry date", installation: "Use installation secret" }

function isFutureExpiry(value: string | null) {
  return value !== null && Date.parse(value) > Date.now()
}

function ApplicationId({ label, value, application }: { label: string; value: string | null; application: string }) {
  const [feedback, setFeedback] = useState("")
  async function copyId() {
    if (!value) return
    try {
      await navigator.clipboard.writeText(value)
      setFeedback(`${label} copied.`)
    } catch {
      setFeedback("Copy failed. Select and copy the ID.")
    }
  }
  return <div className="client-secrets-identity">
    <span className="table-secondary-text">{label}</span>
    <div className="client-secrets-id"><code className="detail-mono">{value || "Not configured"}</code>
      {value ? <Button type="button" variant="ghost" size="sm" onClick={() => void copyId()} aria-label={`Copy ${label} for ${application}`} title={`Copy ${label}`}><Copy size={14} aria-hidden="true" /></Button> : null}
    </div>
    <span className="field-helper-text" role="status">{feedback}</span>
  </div>
}

export default function ClientSecretsPage({ initialStatus, request = fetch, preview = false }: { initialStatus: ClientSecretsResponse; request?: typeof fetch; preview?: boolean }) {
  const router = useRouter()
  const [status, setStatus] = useState(initialStatus)
  const [action, setAction] = useState<keyof typeof actions>("replace")
  const [selectedKey, setSelectedKey] = useState<ClientSecretKey | null>(null)
  const [saving, setSaving] = useState<ClientSecretKey | null>(null)
  const [notice, setNotice] = useState<{ error: boolean; message: string } | null>(null)
  const [secretIdWarning, setSecretIdWarning] = useState(false)

  async function replaceSecret(event: FormEvent<HTMLFormElement>, key: ClientSecretKey) {
    event.preventDefault()
    const form = event.currentTarget
    const data = new FormData(form)
    const replacement = data.get("replacement")
    const value = typeof replacement === "string" ? replacement.trim() : ""
    const expiresAt = secretExpiry(String(data.get("expiry") ?? ""))
    if (looksLikeSecretId(value)) {
      setSecretIdWarning(true)
      return
    }
    if ((action === "replace" && !value) || (action !== "installation" && !isFutureExpiry(expiresAt))) {
      form.reset()
      setNotice({ error: true, message: action === "replace" ? "Enter a replacement secret and an expiry date in the future (DD.MM.YYYY)." : "Enter a valid future expiry date as DD.MM.YYYY." })
      return
    }
    const body = JSON.stringify({ expectedRevision: status.revision,
      value: action === "replace" ? value : undefined, expiresAt: action === "installation" ? undefined : expiresAt })
    form.reset()
    setSecretIdWarning(false)
    setSaving(key)
    setNotice(null)
    try {
      const response = await request(`/api/v1/admin/client-secrets/${key}${action === "replace" ? "" : "/" + action}`, {
        method: action === "replace" ? "PUT" : "POST",
        headers: { "Content-Type": "application/json" },
        body,
        cache: "no-store",
      })
      const payload = await response.json().catch(() => null)
      if (!response.ok) {
        if (response.status === 409) {
          const latest = await request("/api/v1/admin/client-secrets", { cache: "no-store" })
          if (latest.ok) setStatus(await latest.json())
          setSelectedKey(null)
        }
        setNotice({ error: true, message: typeof payload?.message === "string" ? payload.message : "The change could not be saved. Reload the page and try again." })
        return
      }
      setStatus(payload as ClientSecretsResponse)
      setNotice({ error: false, message: `${CLIENT_SECRET_LABELS[key]} ${action === "installation" ? "now uses the installation secret" : action === "expiry" ? "expiry date was corrected" : "client secret was replaced"}.` })
      setSelectedKey(null)
      if (!preview) router.refresh()
    } catch {
      setNotice({ error: true, message: "The console could not confirm the change. Reload this page to check its status before trying again." })
    } finally {
      setSaving(null)
      form.reset()
      setSecretIdWarning(false)
    }
  }

  const selected = status.credentials.find(credential => credential.key === selectedKey)
  const formDisabled = !status.rotationEnabled || saving !== null
  function closeDialog() {
    if (saving) return
    setSelectedKey(null)
    setSecretIdWarning(false)
    if (notice?.error) setNotice(null)
  }

  return <div className="portal-page-stack">
    {!status.rotationEnabled ? <div className="notice-banner notice-banner-warning" role="status">Credential replacement is unavailable until the encrypted store is configured. Ask the platform administrator to complete the installation settings.</div> : null}
    {notice && !selected ? <div className={`notice-banner ${notice.error ? "notice-banner-error" : "notice-banner-success"}`} role={notice.error ? "alert" : "status"}>{notice.message}</div> : null}
    <div className="table-wrap"><table className="ui-table client-secrets-table" aria-label="Client secrets">
      <thead><tr><th scope="col">App registration</th><th scope="col">Source</th><th scope="col">Expiry</th><th scope="col">Last changed</th><th scope="col"><span className="sr-only">Actions</span></th></tr></thead>
      <tbody>{status.credentials.map(credential => {
        const expiry = expiryStatus(credential)
        const application = credential.key === "AZURE_AD_CLIENT_SECRET" ? "Entra sign-in" : "Partner Center"
        return <tr key={credential.key}>
          <td>{application}{!credential.configured ? <p className="table-secondary-text">Not configured</p> : null}
            <ApplicationId label="Tenant ID" value={credential.tenantId} application={application} />
            <ApplicationId label="Client (application) ID" value={credential.clientId} application={application} />
          </td>
          <td data-label="Source">{credential.source === "override" ? "Replaced in STYRIMP" : "Installation"}</td>
          <td data-label="Expiry"><div className="client-secrets-expiry">{credential.expiresAt ? <span>{formatDate(credential.expiresAt)}</span> : null}<Badge variant={expiry.tone}>{expiry.label}</Badge></div></td>
          <td data-label="Last changed">{formatDateTime(credential.changedAt, "Not recorded")}</td>
          <td><div className="portal-page-stack">{(["replace", "expiry", "installation"] as const).map(mode =>
            (mode === "replace" || credential.source === "override") && <Button key={mode} variant="outline" size="sm" disabled={formDisabled}
              onClick={() => { setNotice(null); setSecretIdWarning(false); setAction(mode); setSelectedKey(credential.key) }}
              aria-label={`${actions[mode]} for ${application}`}>{actions[mode]}</Button>)}</div></td>
        </tr>
      })}</tbody>
    </table></div>
    <p className="field-helper-text">Dates and times use Vienna time. Installation secrets have no recorded expiry.</p>
    {selected ? <Modal title={actions[action]} description={CLIENT_SECRET_LABELS[selected.key]} onClose={closeDialog} isBusy={saving !== null}
      footer={<><Button variant="ghost" onClick={closeDialog} disabled={saving !== null}>Cancel</Button><Button type="submit" form="replace-client-secret" disabled={formDisabled || secretIdWarning}>{saving === selected.key ? "Saving changes…" : actions[action]}</Button></>}>
      <form method="post" id="replace-client-secret" className="modal-form" onSubmit={event => void replaceSecret(event, selected.key)}>
        {notice?.error ? <div className="notice-banner notice-banner-error" role="alert">{notice.message}</div> : null}
        {action === "replace" && <div>
          <label className="field-label" htmlFor={`${selected.key}-replacement`}>Replacement secret value</label>
          <Input id={`${selected.key}-replacement`} name="replacement" type="password" autoComplete="new-password" required maxLength={8192} disabled={formDisabled} onChange={event => setSecretIdWarning(looksLikeSecretId(event.target.value))} aria-invalid={secretIdWarning || undefined} aria-describedby={`${selected.key}-help${secretIdWarning ? ` ${selected.key}-warning` : ""}`} />
          <p id={`${selected.key}-help`} className="field-helper-text">Paste the Value column from Entra &gt; Certificates &amp; secrets. Entra shows it only right after you create the secret.</p>
          {secretIdWarning ? <p id={`${selected.key}-warning`} className="field-error-text" role="alert">This looks like a Secret ID. Paste the secret Value instead.</p> : null}
        </div>}
        {action === "installation" ? <p>STYRIMP will check the installation secret with Microsoft first. If it works, the saved secret will be removed. This leaves both credentials in Entra unchanged.</p> : <div>
          <label className="field-label" htmlFor={`${selected.key}-expiry`}>Expiry date</label>
          <Input id={`${selected.key}-expiry`} name="expiry" type="text" placeholder="DD.MM.YYYY" required disabled={formDisabled}
            defaultValue={action === "expiry" ? formatDate(selected.expiresAt, "") : ""} />
          <p className="field-helper-text">Use the date shown in Entra (DD.MM.YYYY). STYRIMP records the end of that day in Vienna.</p>
        </div>}
      </form>
    </Modal> : null}
  </div>
}
