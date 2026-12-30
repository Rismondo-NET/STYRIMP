"use client"

import { useState, type FormEvent } from "react"
import { sourceLink } from "@/lib/source"
import { buildLinks } from "@/lib/navigation"
import RegistrationGuide from "./RegistrationGuide"
import AppReplacementDialog from "./AppReplacementDialog"
import { useQueryClient } from "@tanstack/react-query"
import { useRouter } from "next/navigation"
import { Copy } from "lucide-react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Badge } from "@/components/ui/badge"
import Modal from "@/components/ui/modal"
import { accessTime, entraLink, nextStep, expiryStatus, looksLikeSecretId, secretExpiry } from "@/lib/client-secrets/presentation"
import { CLIENT_SECRET_LABELS, type ClientSecretStatus, type ClientSecretKey, type ClientSecretsResponse } from "@/types/client-secrets"
import { formatDate, formatDateTime } from "@/lib/datetime"

const actions = { check: "Check secret", replace: "Replace secret", expiry: "Correct expiry date", installation: "Use installation secret", switch: "Replace app" }
const docs = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/"
const apps = {
  AZURE_AD_CLIENT_SECRET: ["MSP", "Required", "Signs in staff and customer guests. If it fails, they cannot sign in or renew their sessions."],
  PARTNER_CENTER_CLIENT_SECRET: ["PARTNER-CENTER", "Required", "Reads customers, licenses and devices. If it fails, these syncs stop. Azure costs also need PartnerBilling.Read.All."],
  CUSTOMER_PORTAL_CLIENT_SECRET: ["CUSTOMER-PORTAL", "Optional", "Lets customers sign in with their own organisation. If it fails, organisation sign-in stops. Guests can still use STYRIMP - MSP."],
}

function guideSection(key: ClientSecretKey, section: string) {
  return docs + "APP-" + apps[key][0] + ".md#" + section
}

function actionLabel(item: ClientSecretStatus, mode: keyof typeof actions) {
  if (mode === "switch" && item.replacement?.state === "prepared") return "Review replacement"
  if (mode === "switch" && item.replacement?.state === "active") return "Manage replacement"
  if (mode === "expiry" && item.source === "environment") return "Record expiry date"
  if (mode === "installation" && item.key === "CUSTOMER_PORTAL_CLIENT_SECRET")
    return item.installationAvailable && !item.unreadable ? "Use installation values" : "Remove app"
  return actions[mode]
}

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
      setFeedback("Copy failed. Select and copy the text.")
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

export default function ClientSecretsPage({ initialStatus, request = fetch, preview = false, signedInAt, missingHosts = [], staffRedirects = [], portalRedirects = [] }: {
  signedInAt?: string; missingHosts?: string[]; staffRedirects?: string[]; portalRedirects?: string[]; initialStatus: ClientSecretsResponse; request?: typeof fetch; preview?: boolean }) {
  const router = useRouter()
  const cache = useQueryClient()
  function update(result: ClientSecretsResponse) {
    setStatus(result)
    if (!preview) cache.setQueryData(["app-registrations"], result)
  }
  const links = buildLinks({ variant: "admin", roles: ["Partner.Admin"], preview })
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
    if ((action === "replace" && (!value || !isFutureExpiry(expiresAt))) ||
        (action === "expiry" && (!expiresAt || (selected?.source === "override" && !isFutureExpiry(expiresAt))))) {
      form.reset()
      setNotice({ error: true, message: action === "replace" ? "Enter a replacement secret and an expiry date in the future (DD.MM.YYYY)." : selected?.source === "environment" ? "Enter the expiry date as DD.MM.YYYY." : "Enter a valid future expiry date as DD.MM.YYYY." })
      return
    }
    const body = JSON.stringify({ expectedRevision: selected?.revision ?? status.revision,
      clientId: action === "replace" && key === "CUSTOMER_PORTAL_CLIENT_SECRET" ? selected?.clientId : undefined,
      value: action === "replace" ? value : undefined, expiresAt: action === "replace" || action === "expiry" ? expiresAt : undefined })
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
        if (response.status === 409 || action === "check") {
          const latest = await request("/api/v1/admin/client-secrets", { cache: "no-store" })
          if (latest.ok) update(await latest.json())
          setSelectedKey(null)
        }
        setNotice({ error: true, message: typeof payload?.message === "string" && (!value || !payload.message.includes(value)) ? payload.message : "The change could not be saved. Reload the page and try again." })
        return
      }
      update(payload as ClientSecretsResponse)
      setNotice({ error: false, message: key === "CUSTOMER_PORTAL_CLIENT_SECRET" && action === "installation"
        ? selected?.installationAvailable && !selected.unreadable ? "Customer sign-in now uses the installation values." : "STYRIMP - Customer Portal removed."
        : `${CLIENT_SECRET_LABELS[key]} ${action === "installation" ? "now uses the installation secret" : action === "check" ? "secret was accepted by Microsoft" : action === "expiry" ? "expiry date was recorded" : "client secret was replaced"}.` })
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
    <p className="field-helper-text">Check secret contacts Microsoft to verify the secret only. Times are shown in Vienna time.</p>
    {status.credentials.map(credential => {
      const { key, clientId, tenantId, unreadable, configured, source, expiresAt, changedAt, checkedAt } = credential
      const [, required, purpose] = apps[key]
      const application = CLIENT_SECRET_LABELS[key]
      const customer = key === "CUSTOMER_PORTAL_CLIENT_SECRET"
      const partner = key === "PARTNER_CENTER_CLIENT_SECRET"
      const redirects = customer ? portalRedirects : staffRedirects
      const entra = entraLink(clientId)
      const ready = configured && entra && entraLink(tenantId)
      const expiry = expiryStatus(credential)
      const next = nextStep(credential)
      const access = initialStatus.access
      const replacement = credential.replacement?.state
      const canRevert = source === "override" && (!replacement || replacement === "none") && (customer || credential.installationAvailable)
      const modes: (keyof typeof actions)[] = []
      if (unreadable) {
        if (customer && replacement !== "unreadable") modes.push("installation")
      } else {
        if (ready) modes.push("check", "replace", "expiry")
        if ((partner || customer) && ready && status.rotationEnabled) modes.push("switch")
        if (canRevert) modes.push("installation")
      }
      return <section key={key} className="registration" id={customer ? "customer-app-entry" : undefined} aria-labelledby={key}>
        <header><h2 id={key}>{application}</h2><Badge variant="neutral">{required}</Badge>
          <a className="summary-link" href={guideSection(key, "enter-it-in-styrimp")} target="_blank" rel="noreferrer">Setup guide</a>
          <a className="summary-link" href={guideSection(key, "recover-over-ssh")} target="_blank" rel="noreferrer">SSH recovery</a>
          {entra && <a className="summary-link" href={entra} target="_blank" rel="noreferrer">Open in Entra</a>}
        </header>
        <p>{purpose}</p>
        <div className="registration-details">
          <div>
            <ApplicationId label="Tenant ID" value={tenantId} application={application} />
            <ApplicationId label="Client (application) ID" value={clientId} application={application} />
            {!partner && (redirects.length ? redirects.map(uri => <ApplicationId key={uri} label="Web redirect URI" value={uri} application={application} />)
              : <p className="field-helper-text">Redirect addresses unavailable. Check Settings &gt; General.</p>)}
            {!partner && <a className="summary-link" href={guideSection(key, "redirect-addresses")} target="_blank" rel="noreferrer">Where to enter redirect addresses</a>}
          </div>
          <dl>
            <dt>Configured</dt><dd>{unreadable ? "Cannot read settings" : ready ? "Yes" : "No"}</dd>
            <dt>Secret source</dt><dd>{!configured ? "—" : source === "override" ? "Replaced in STYRIMP" + (changedAt ? " on " + formatDate(changedAt) : "") : "Installation"}</dd>
            <dt>Expiry</dt><dd>{configured ? <>{expiresAt && formatDate(expiresAt)} <Badge variant={expiry.tone}>{expiry.label}</Badge></> : "—"}</dd>
            <dt>Secret accepted by Microsoft</dt><dd>{formatDateTime(checkedAt, "Not checked by STYRIMP")}</dd>
            <dt>{customer ? "Last customer sign-in" : partner ? "Last license or device sync" : "Your current sign-in"}</dt>
            <dd>{accessTime(credential, customer ? access?.customer : partner ? access?.inventory : signedInAt)}</dd>
            {partner && <><dt>Last Azure cost sync</dt><dd>{accessTime(credential, access?.costs)}</dd></>}
          </dl>
        </div>
        {replacement === "prepared" && <p>Replacement checked. The current app is still in use.</p>}
        {replacement === "active" && <p>The previous app is available. Verify access before finishing the replacement.</p>}
        {credential.replacement?.originalUnreadable && <p className="field-error-text">The original credential file cannot be read. Restore it from a backup before clearing this replacement.</p>}
        {replacement === "unreadable" && <p className="field-error-text">App replacements cannot be read. Restore a backup or use SSH recovery.</p>}
        {key === "AZURE_AD_CLIENT_SECRET" && <>
          <p><strong>Staff check</strong> · {access?.staffConfirmedAt ? "Confirmed on " + formatDate(access.staffConfirmedAt) : access ? "Not confirmed" : "Not available"}</p>
          {access?.staffMembership === "Guest" && <p className="field-error-text">You signed in as a guest. The next version will refuse this account. Ask a partner administrator who is a directory member to sign in.</p>}
          {access?.staffConfirmedAt && access.staffConfirmationCurrent === false && <p>This confirmation is older than seven days. Sign out and sign in again as a partner administrator before you install the next version.</p>}
          {access && (!access.staffConfirmedAt || access.staffMembership === "Unknown") && <p>In Entra ID &gt; App registrations &gt; STYRIMP - MSP &gt; Token configuration, add the optional claim <code>acct</code> to the access token. Then sign out and sign in again as a partner administrator who is a directory member.</p>}
        </>}
        {customer && ready && <p>Administrator consent in each customer directory · Not verified</p>}
        {partner && ready && <p>Device write permissions · Not verified</p>}
        {replacement !== "unreadable" && next && <p className={unreadable || credential.expired ? "field-error-text" : ""}>Next step · {next}</p>}
        <footer>
          <RegistrationGuide app={credential} redirects={redirects} missingHosts={missingHosts} general={links.general} customerSignIn={links.customerSignIn} />
          {customer && !unreadable && <a className="summary-link" href={links.customerSignIn + (preview && configured ? "?mode=ready" : "")}>{configured ? "Manage customer sign-in" : "Set up customer app"}</a>}
          {modes.map(mode => <Button key={mode} variant="outline" size="sm" disabled={formDisabled}
            onClick={() => { setNotice(null); setSecretIdWarning(false); setAction(mode); setSelectedKey(key) }}
            aria-label={actionLabel(credential, mode) + " for " + application}>{actionLabel(credential, mode)}</Button>)}
        </footer>
      </section>
    })}
    {selected && action === "switch" ?
      <AppReplacementDialog app={selected} revision={selected.revision ?? status.revision} redirects={portalRedirects}
        request={request} close={closeDialog} update={update} done={(result, message) => {
          update(result)
          setSelectedKey(null)
          setNotice({ error: false, message })
          if (!preview) router.refresh()
        }} />
    : selected ? <Modal title={actionLabel(selected, action)} description={CLIENT_SECRET_LABELS[selected.key]} onClose={closeDialog} isBusy={saving !== null}
      footer={<><Button variant="ghost" onClick={closeDialog} disabled={saving !== null}>Cancel</Button><Button type="submit" form="replace-client-secret" disabled={formDisabled || secretIdWarning}>{saving === selected.key ? action === "check" ? "Checking secret…" : "Saving changes…" : actionLabel(selected, action)}</Button></>}>
      <form method="post" id="replace-client-secret" className="modal-form" onSubmit={event => void replaceSecret(event, selected.key)}>
        {notice?.error ? <div className="notice-banner notice-banner-error" role="alert">{notice.message}</div> : null}
        {notice?.error && <a className="summary-link" href={guideSection(selected.key, "usual-errors")} target="_blank" rel="noreferrer">Usual errors</a>}
        {action === "replace" && <div>
          <p>Keep this client ID. Create a second secret in Entra and paste its value below. STYRIMP checks it with Microsoft before using it. Verify access works before deleting the old secret in Entra. <a className="summary-link" href={guideSection(selected.key, "rotate-the-secret-without-downtime")} target="_blank" rel="noreferrer">Rotation guide</a></p>
          <p className="field-helper-text">{selected.installationAvailable ? selected.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
            ? "Use installation values restores the original app and secret while they are still valid."
            : "Use installation secret brings back the installation secret while it is still valid." : "There is no installation secret to switch back to. Keep the old secret until you have verified access."}</p>
          <label className="field-label" htmlFor={`${selected.key}-replacement`}>Replacement secret value</label>
          <Input id={`${selected.key}-replacement`} name="replacement" type="password" autoComplete="new-password" required maxLength={8192} disabled={formDisabled} onChange={event => setSecretIdWarning(looksLikeSecretId(event.target.value))} aria-invalid={secretIdWarning || undefined} aria-describedby={`${selected.key}-help${secretIdWarning ? ` ${selected.key}-warning` : ""}`} />
          <p id={`${selected.key}-help`} className="field-helper-text">Paste the Value column from Entra &gt; Certificates &amp; secrets. Entra shows it only right after you create the secret. {selected.key === "AZURE_AD_CLIENT_SECRET" && <a className="summary-link" href={guideSection(selected.key, "create-the-secret")} target="_blank" rel="noreferrer">Create a secret</a>}</p>
          {secretIdWarning ? <p id={`${selected.key}-warning`} className="field-error-text" role="alert">This looks like a Secret ID. Paste the secret Value instead.</p> : null}
        </div>}
        {action === "check" ? <p>STYRIMP contacts Microsoft to request a token with the current secret. This does not change settings or test permissions. <a className="summary-link" href={guideSection(selected.key, "check-that-it-works")} target="_blank" rel="noreferrer">How to verify access</a></p> : action === "installation" && selected.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
          ? <p>{selected.unreadable ? `The saved app cannot be read and will be deleted. Staff and Partner Center secrets stay unchanged. ${selected.installationAvailable ? "Customer sign-in then uses the installation values." : "Set the app up again afterwards."}`
            : selected.installationAvailable ? "STYRIMP will check the installation values with Microsoft before removing the saved app. If the client ID differs, use Replace app instead." : "Customers will no longer be able to sign in with their own organisation. Their approvals and roles will stay in place."}</p>
          : action === "installation" ? <p>STYRIMP will check the installation secret with Microsoft first. If it works, the saved secret will be removed. This leaves both credentials in Entra unchanged.</p> : <div>
          <label className="field-label" htmlFor={`${selected.key}-expiry`}>Expiry date</label>
          <Input id={`${selected.key}-expiry`} name="expiry" type="text" placeholder="DD.MM.YYYY" required disabled={formDisabled}
            defaultValue={action === "expiry" ? formatDate(selected.expiresAt, "") : ""} />
          <p className="field-helper-text">Use the date shown in Entra (DD.MM.YYYY). STYRIMP records the end of that day in Vienna.</p>
        </div>}
      </form>
    </Modal> : null}
  </div>
}
