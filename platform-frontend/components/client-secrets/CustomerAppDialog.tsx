"use client"

import { useRef, useState, type FormEvent } from "react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { customerAppProblem, looksLikeSecretId, secretExpiry } from "@/lib/client-secrets/presentation"
import { sourceLink } from "@/lib/source"
import type { ClientSecretStatus, ClientSecretsResponse } from "@/types/client-secrets"
import CopyManifest from "./CopyManifest"
import styles from "./CustomerAppDialog.module.css"

type Props = {
  app: ClientSecretStatus
  apps: ClientSecretStatus[]
  redirects?: string[]
  request: typeof fetch
  close: () => void
  saved: (status: ClientSecretsResponse) => void
}

export default function CustomerAppDialog({ app, apps, redirects, request, close, saved }: Props) {
  const [instructions, showInstructions] = useState(!app.configured)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const [secretId, setSecretId] = useState(false)
  const [manifestId, setManifestId] = useState("")
  const client = useRef<HTMLInputElement>(null)
  const guide = useRef<HTMLAnchorElement>(null)
  const problem = useRef<HTMLParagraphElement>(null)
  const docs = sourceLink(process.env.STYRIMP_VERSION || "").replace("/tree/", "/blob/") + "/docs/"

  function step(first: boolean) {
    showInstructions(first)
    requestAnimationFrame(() => (first ? guide : client).current?.focus())
  }

  function fail(message: string) {
    setError(message)
    requestAnimationFrame(() => problem.current?.focus())
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (busy || instructions || secretId) return
    const form = event.currentTarget
    const fields = new FormData(form)
    const clientId = String(fields.get("clientId")).trim()
    const value = String(fields.get("replacement")).trim()
    const expiresAt = secretExpiry(String(fields.get("expiry")))
    const issue = customerAppProblem(clientId, value, expiresAt)
    if (issue) return fail(issue)
    setBusy(true)
    setError("")
    try {
      const response = await request("/api/v1/admin/client-secrets/CUSTOMER_PORTAL_CLIENT_SECRET", {
        method: "PUT", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ clientId, value, expiresAt, expectedRevision: app.revision }),
      })
      const result = await response.json()
      if (!response.ok) return fail(typeof result?.message === "string" && !result.message.includes(value) ? result.message : "The app could not be saved. Check the values and try again.")
      form.reset()
      saved(result)
    } catch {
      fail("The console could not confirm the change. Reload the page to check before trying again.")
    } finally { setBusy(false) }
  }

  return <Modal title={app.configured ? "Manage STYRIMP - Customer Portal" : "Set up customer app"} className={styles.dialog} dismissible
    description={instructions ? "1 of 2 · Register the app in Microsoft Entra" : redirects ? "2 of 2 · Enter the details from Entra" : "Check the app in your partner tenant before saving."}
    onClose={close} isBusy={busy} footer={<>
      <Button variant="ghost" onClick={close} disabled={busy}>Cancel</Button>
      {instructions ? <Button onClick={() => step(false)}>Enter app details</Button> : <>
        {redirects && <Button variant="outline" onClick={() => step(true)} disabled={busy}>{app.configured ? "Guide" : "Back"}</Button>}
        <Button type="submit" form="customer-app" disabled={busy || secretId}>{busy ? "Checking app…" : "Check and save"}</Button>
      </>}
    </>}>
    <div hidden={!instructions} className={styles.steps}>
      <a className="summary-link" ref={guide} href={docs + "APP-CUSTOMER-PORTAL.md"} target="_blank" rel="noreferrer">Open the full guide</a>
      {app.configured ? <p>Keep this app’s manifest. Use Check manifest in Settings &gt; App registrations before making any manual changes.</p> : <ol>
        <li>In your partner tenant, open <a className="summary-link" href="https://entra.microsoft.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade" target="_blank" rel="noreferrer">Entra app registrations</a>.
          Register STYRIMP - Customer Portal for multiple Entra tenants, work or school accounts only. Leave Redirect URI empty.</li>
        <li><CopyManifest app={app} apps={apps} redirects={redirects ?? []} onClientId={setManifestId} /></li>
        <li>Review the five delegated permissions before sharing the consent link. Each customer administrator reviews consent separately. Approve access and assign roles in STYRIMP.</li>
        <li>Under <strong>Certificates &amp; secrets</strong>, create a client secret. Copy its <strong>Value</strong> and note its expiry.</li>
      </ol>}
      <details>
        <summary>Manual setup and Web addresses</summary>
        <ol>
          <li>Under <strong>Authentication</strong>, add each exact HTTPS redirect URI to the <strong>Web</strong> platform.
            {redirects?.length ? redirects.map(uri => <div key={uri} className={styles.address}>
              <code>{uri}</code><CopyValue value={uri} label={uri} />
            </div>) : <p role="alert">Redirect addresses are unavailable. Check Settings &gt; General and reload this page.</p>}</li>
          <li>Under <strong>Expose an API</strong>, set <code>api://&lt;client ID&gt;</code> and add the scope <code>access_as_user</code>. We recommend <strong>Admins only</strong>. Use “Use the customer portal” as the display name and “Sign in to the customer portal and call its API as the signed-in user” as the description. Enable the scope.</li>
          <li>In <strong>Manifest</strong>, set <code>api.requestedAccessTokenVersion</code> to <code>2</code>. Add these entries to the list <code>optionalClaims.accessToken</code>:
            <pre><code>{`{ "name": "acct", "essential": false },
{ "name": "amr", "essential": false },
{ "name": "email", "essential": false }`}</code></pre>
            If <code>optionalClaims</code> is <code>null</code>, replace it with <code>{`{ "accessToken": [ … ] }`}</code>. Require <code>acct</code> = 0 and <code>mfa</code> in <code>amr</code>. Email is optional. Keep <code>idtyp</code> out of user tokens. Choose <strong>Save</strong>.</li>
          <li>STYRIMP requests these scopes at sign-in and renewal. For admin consent, open <strong>API permissions</strong> and list the Microsoft Graph delegated scopes <code>openid</code>, <code>profile</code>, <code>email</code> and <code>offline_access</code> under <strong>OpenId permissions</strong>. Add this app’s delegated <code>access_as_user</code> under <strong>My APIs</strong>. Review any extra entries with the owner before sending the consent link. STYRIMP does not use <code>User.Read</code>. For an existing app, follow <a className="summary-link" href={docs + "APP-REGISTRATION.md#clean-up-an-existing-app"} target="_blank" rel="noreferrer">Clean up an existing app</a>.</li>
        </ol>
      </details>
    </div>
    {/* Uncontrolled fields stay mounted across steps and failed checks. Closing unmounts the entire dialog. */}
    <div hidden={instructions}>
      <form method="post" id="customer-app" noValidate className="modal-form" onSubmit={submit}>
        {error && <p className="notice-banner notice-banner-error" role="alert" ref={problem} tabIndex={-1}>{error}</p>}
        <div>
          <label className="field-label" htmlFor="customer-client-id">Client (application) ID</label>
          <Input ref={client} name="clientId" id="customer-client-id" required maxLength={36} defaultValue={app.clientId ?? manifestId} readOnly={app.configured} disabled={busy || instructions} />
          <p className="field-helper-text">{app.configured ? "To change the client ID, choose Replace app in Settings > App registrations." : "Use a separate app from staff and Partner Center."}</p>
        </div>
        <div>
          <label className="field-label" htmlFor="customer-value">Secret value</label>
          <Input type="password" autoComplete="new-password" id="customer-value" name="replacement" maxLength={8192} required disabled={busy || instructions}
            onChange={event => setSecretId(looksLikeSecretId(event.target.value))} aria-invalid={secretId || undefined} />
          {secretId && <p className="field-error-text" role="alert">This looks like a Secret ID. Paste the secret Value instead.</p>}
        </div>
        <div>
          <label className="field-label" htmlFor="customer-expiry">Expiry date</label>
          <Input id="customer-expiry" name="expiry" required placeholder="DD.MM.YYYY" disabled={busy || instructions} />
          <p className="field-helper-text">Enter the date shown in Entra as DD.MM.YYYY. Reminders start 30 days before expiry.</p>
        </div>
        <p>After saving, turn on sign-in for the customer. Send their administrator the consent link. Review each request under Access requests.</p>
      </form>
    </div>
  </Modal>
}
