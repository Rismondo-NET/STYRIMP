import { useId, useState } from "react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { buildManifest } from "@/lib/client-secrets/manifest"
import { CLIENT_SECRET_LABELS, type ClientSecretStatus } from "@/types/client-secrets"
import styles from "./CopyManifest.module.css"

type Props = {
  app: ClientSecretStatus
  apps: ClientSecretStatus[]
  redirects: string[]
  onClientId?: (value: string) => void
}

export default function CopyManifest({ app, apps, redirects, onClientId }: Props) {
  const id = useId()
  const [clientId, setClientId] = useState("")
  const [error, setError] = useState("")
  const [status, setStatus] = useState("")
  const [manual, setManual] = useState("")

  function clear() {
    setError("")
    setStatus("")
    setManual("")
  }

  async function copy(index: number) {
    clear()
    const entered = clientId.trim().toLowerCase()
    const owner = entered && apps.find(other => [other.clientId, other.replacement?.previousId, other.replacement?.preparedId]
      .some(saved => saved?.toLowerCase() === entered))
    if (owner) return setError(`${CLIENT_SECRET_LABELS[owner.key]} already uses this app. ` + (owner.key === app.key
      ? "Choose Check manifest in Settings > App registrations." : "Register a separate app and enter its client ID."))
    let block: string
    try {
      block = (await buildManifest(app.key, entered, redirects))[index]
    } catch (issue) {
      return setError(issue instanceof Error && issue.name === "Error" ? issue.message : "Could not build the manifest. Use the manual steps.")
    }
    onClientId?.(entered)
    try {
      await navigator.clipboard.writeText(block)
      setStatus(index ? "Manifest 2 copied. Paste it over the manifest of the same app and save." : "Manifest 1 copied. Paste it over the whole manifest and save, then copy manifest 2.")
    } catch {
      setManual(block)
    }
  }

  return <div className={styles.copy}>
    <p id={id + "new"} className="notice-banner notice-banner-warning">New apps only: just registered, without a secret, consent or other settings. Pasting over an existing or shared app would drop its other settings. Use Check manifest and the manual steps in Settings &gt; App registrations. If an address changes later, edit it under Authentication &gt; Web instead of pasting again.</p>
    <label className="field-label">New application (client) ID from Overview
      <Input value={clientId} aria-invalid={!!error} aria-describedby={error ? `${id}new ${id}error` : id + "new"} autoComplete="off" spellCheck={false} onChange={event => { clear(); setClientId(event.target.value) }} />
    </label>
    <p>Open Manifest in the new app and check that its appId is this client ID. Paste manifest 1 over the whole text and save. Then do the same with manifest 2, which adds the permissions.</p>
    <p className="field-helper-text">If Entra refuses a save, reload the page there and use the manual steps.</p>
    <div className={styles.actions}>
      <Button type="button" variant="outline" onClick={() => copy(0)}>Copy manifest 1</Button>
      <Button type="button" variant="outline" onClick={() => copy(1)}>Copy manifest 2</Button>
    </div>
    {error && <p id={id + "error"} className="field-error-text" role="alert">{error}</p>}
    <div role="status">{manual ? "Clipboard unavailable. Select and copy the JSON below." : status}</div>
    {manual && <textarea className="ui-input" aria-label="Manifest JSON" rows={6} readOnly value={manual} onFocus={event => event.target.select()} />}
  </div>
}
