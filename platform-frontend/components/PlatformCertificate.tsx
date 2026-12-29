"use client"

import { useEffect, useState } from "react"
import { CircleAlert, ShieldCheck } from "lucide-react"
import { Button } from "@/components/ui/button"
import Modal from "@/components/ui/modal"
import { formatDateTime } from "@/lib/datetime"
import CertificateUpload from "@/components/CertificateUpload"
import SettingsNav from "@/components/SettingsNav"
import { certificateWarning, deploymentText, type CertificateSettings } from "@/lib/certificate"

const base = "/api/v1/admin/certificate"
export default function PlatformCertificate({ initial, preview = false, referenceTime }: { initial: CertificateSettings | null; preview?: boolean; referenceTime?: number }) {
  const [settings, setSettings] = useState(initial)
  const [now, setNow] = useState(referenceTime ?? Date.now)
  const [dialog, setDialog] = useState<"upload" | "internal" | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState("")
  const [offline, setOffline] = useState(!initial)
  const [refresh, setRefresh] = useState(false)
  const installing = settings?.deployment?.state === "installing"

  useEffect(() => {
    if (preview || dialog) return
    const controller = new AbortController()
    const timer = setInterval(async () => {
      try {
        const response = await fetch(base, { cache: "no-store", signal: controller.signal })
        if (!response.ok) throw new Error()
        const data = await response.json()
        if (!controller.signal.aborted) { setSettings(data); setOffline(false); setRefresh(false); setNow(Date.now()) }
      } catch {
        if (!controller.signal.aborted) setOffline(true)
      }
    }, offline ? 4000 : refresh ? 1000 : installing ? 4000 : 30000)
    return () => { controller.abort(); clearInterval(timer) }
  }, [dialog, installing, offline, preview, refresh])

  const cert = settings?.certificate
  const warning = cert && !settings.automatic ? certificateWarning(cert.notAfter, now) : null
  const latest = settings?.deployment
  async function switchToInternal() {
    if (!settings || !cert || saving) return
    setSaving(true)
    try {
      const deploymentId = crypto.randomUUID()
      if (preview) {
        setSettings({ ...settings, automatic: true, internalDeployment: true, issuer: "Example local authority",
          certificate: { ...cert, fingerprint: "b".repeat(64), notAfter: new Date(now + 43200000).toISOString() },
          deployment: { deploymentId, state: "installed", code: "", updatedAt: new Date(now).toISOString(), fingerprint: "b".repeat(64) } })
      } else {
        const response = await fetch(base + "/internal", {
          method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ deploymentId, expectedFingerprint: cert.fingerprint, confirm: true }), signal: AbortSignal.timeout(30000),
        })
        const data = await response.json()
        if (!response.ok) {
          setError(data.error || data.message || "Review the current certificate and try again.")
          return
        }
        setSettings({ ...settings, deployment: data, internalDeployment: true })
      }
      setDialog(null)
    } catch {
      setDialog(null)
      setOffline(true)
    } finally { setRefresh(true); setSaving(false) }
  }

  return <div className="portal-page-stack certificate-page">
    <header className="portal-page-title"><h1>Certificate</h1></header>
    <SettingsNav active="certificate" preview={preview} />
    {offline && <div role="status" className="notice-banner notice-banner-error">Could not refresh the certificate. Retrying automatically.</div>}
    <section className="overview-panel">
      <div className="update-summary">
        <h2>{warning || !cert || latest?.state === "failed" ? <CircleAlert className="state-icon is-attention" /> : <ShieldCheck className="state-icon is-ok" />}Console HTTPS · Vienna time</h2>
        <div className="update-actions">
          {cert && !settings.automatic && <Button variant="outline" onClick={() => { setError(""); setDialog("internal") }}
            disabled={offline || installing}>Use internal certificate</Button>}
          <Button onClick={() => setDialog("upload")} disabled={!cert || offline || installing}>Replace certificate</Button>
        </div>
      </div>
      {warning && <p className="certificate-warning" role="status">{warning}</p>}
      {cert && settings.automatic && <p className="certificate-line">Internal certificate. The server renews it automatically, but browsers do not trust it. Replace it with a certificate from your certification authority.</p>}
      {cert && settings.message && <p className="certificate-warning" role="status">{settings.message}</p>}
      {cert ? <dl className="certificate-details">
        {settings.customerCertificate && <><dt>Customer portal certificate</dt>
          <dd>{settings.customerCertificate.dnsNames.join(", ")} · Expires {formatDateTime(settings.customerCertificate.notAfter)}</dd></>}
        <dt>DNS names</dt><dd>{cert.dnsNames.join(", ") || "No DNS names"}</dd>
        <dt>Issuer</dt><dd>{settings.issuer}</dd>
        <dt>Expires</dt><dd>{formatDateTime(cert.notAfter)}</dd>
        <dt>SHA-256</dt><dd><code>{cert.fingerprint}</code></dd>
      </dl> : <p className="certificate-line">{settings?.message || "Certificate details are unavailable. Check the host service."}</p>}
      <div className="certificate-line" role="status">
        <div><strong>Latest deployment</strong>
          <p>{settings ? deploymentText(settings) : "Unavailable"}</p>
          {latest && <small>{formatDateTime(latest.updatedAt)} · {latest.deploymentId}</small>}
        </div>
      </div>
    </section>
    {dialog === "internal" && <Modal title="Use internal certificate?" description="This replaces the current certificate. Browsers will warn or block access unless they trust the internal authority."
      isBusy={saving} onClose={() => setDialog(null)}
      footer={<><Button variant="outline" disabled={saving} onClick={() => setDialog(null)}>Cancel</Button>
        <Button disabled={saving} onClick={() => void switchToInternal()}>{saving ? "Submitting change…" : "Use internal certificate"}</Button></>}>
      <p>Connected services such as VERNIMP must trust the internal authority. Check their trust settings before switching.</p>
      {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
    </Modal>}
    {dialog === "upload" && settings && <CertificateUpload preview={preview} onClose={() => setDialog(null)} onSubmitted={deployment => {
      setSettings({ ...settings, deployment, internalDeployment: false })
      setRefresh(true)
      setDialog(null)
    }} />}
  </div>
}
