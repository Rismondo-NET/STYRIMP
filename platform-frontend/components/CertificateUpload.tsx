"use client"

import { useRef, useState, type FormEvent } from "react"
import { Button } from "@/components/ui/button"
import { formatDateTime } from "@/lib/datetime"
import Modal from "@/components/ui/modal"
import { certificateFileError, uploadFiles, type CertificatePreview, type CertificateSettings } from "@/lib/certificate"

type Deployment = NonNullable<CertificateSettings["deployment"]>

export default function CertificateUpload({ preview, onClose, onSubmitted }: {
  preview: boolean
  onClose: () => void
  onSubmitted: (deployment: Deployment) => void
}) {
  const [pem, setPem] = useState(false)
  const [checked, setChecked] = useState<CertificatePreview | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const files = useRef<Awaited<ReturnType<typeof uploadFiles>> | null>(null)

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy) return
    setError("")
    setBusy(true)
    try {
      if (!checked) {
        const data = new FormData(event.currentTarget)
        const file = data.get("certificate") as File
        const key = pem ? data.get("key") as File : undefined
        const problem = certificateFileError(file, key)
        if (problem) { setError(problem); return }
        if (preview) {
          setChecked({ deploymentId: "preview", expectedFingerprint: "a".repeat(64), certificate: {
            dnsNames: ["console.example.test", "access.example.test"], issuer: "Example Issuing CA",
            notAfter: "2027-12-27T00:00:00Z", fingerprint: "b".repeat(64),
          } })
          return
        }
        files.current = await uploadFiles(file, key, String(data.get("password") ?? ""))
      }
      const confirmation = checked && { deploymentId: checked.deploymentId,
        expectedFingerprint: checked.expectedFingerprint, fingerprint: checked.certificate.fingerprint }
      const response = await fetch("/api/v1/admin/certificate/" + (checked ? "deployments" : "preview"), {
        method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ ...files.current, ...confirmation }), signal: AbortSignal.timeout(30000),
      })
      const data = await response.json()
      if (!response.ok) {
        if (!checked) files.current = null
        setError(data.error || data.message || "Check the certificate files and try again.")
      } else if (checked) {
        files.current = null
        onSubmitted(data)
      } else setChecked(data)
    } catch {
      if (!checked) files.current = null
      setError(checked ? "Installation could not be confirmed. Close this dialog and check the latest deployment."
        : "The files could not be checked. Check the files and your connection, then try again.")
    } finally { setBusy(false) }
  }

  return <Modal title={checked ? "Install certificate" : "Replace certificate"} dismissible={!checked} isBusy={busy} onClose={onClose}
    description={preview ? "Preview only. The example result does not check or install your files."
      : checked ? "Confirm the new certificate for the console. If verification fails, the host will try to restore the previous certificate."
        : "Include all console DNS names and issuing certificates. Checking the files leaves the current certificate in place."}
    footer={<>
      {checked && <Button variant="outline" disabled={busy} onClick={() => {
        files.current = null
        setChecked(null)
        setError("")
      }}>Change files</Button>}
      <Button form="replace-certificate" type="submit" disabled={busy || (preview && Boolean(checked))}>
        {busy ? checked ? "Submitting certificate…" : "Checking certificate…" : checked ? "Install certificate" : "Check certificate"}
      </Button>
    </>}>
    <form className="certificate-form" id="replace-certificate" onSubmit={submit} autoComplete="off">
      {checked ? <dl className="certificate-details">
        <dt>DNS names</dt><dd>{checked.certificate.dnsNames.join(", ")}</dd>
        <dt>Issuer</dt><dd>{checked.certificate.issuer}</dd>
        <dt>Expires</dt><dd>{formatDateTime(checked.certificate.notAfter)} Vienna</dd>
        <dt>SHA-256</dt><dd><code>{checked.certificate.fingerprint}</code></dd>
      </dl> : <>
        <fieldset disabled={busy}><legend>File format</legend>
          <label><input type="radio" name="format" checked={!pem} onChange={() => { setPem(false); setError("") }} />PFX with password</label>
          <label><input type="radio" name="format" checked={pem} onChange={() => { setPem(true); setError("") }} />PEM chain and key</label>
        </fieldset>
        <label key={pem ? "pem" : "pfx"}>{pem ? "PEM chain, leaf first" : "PFX file"} (up to 1 MiB)
          <input required disabled={busy} type="file" name="certificate" accept={pem ? ".pem,.crt,.cer" : ".pfx,.p12"} />
        </label>
        {pem ? <label>Unencrypted PEM key (up to 32 KiB)
          <input required disabled={busy} type="file" name="key" accept=".key,.pem" />
        </label> : <label>PFX password
          <input disabled={busy} className="ui-input" type="password" name="password" maxLength={4000} autoComplete="new-password" />
        </label>}
      </>}
      {error && <p className="notice-banner notice-banner-error" role="alert">{error}</p>}
    </form>
  </Modal>
}
