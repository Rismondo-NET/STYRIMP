"use client"

import { useEffect, useRef, useState, type FormEvent } from "react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { customerAppProblem, secretExpiry } from "@/lib/client-secrets/presentation"
import { formatDate, formatDateTime } from "@/lib/datetime"
import { CLIENT_SECRET_LABELS, type AppImpact, type ClientSecretStatus, type ClientSecretsResponse } from "@/types/client-secrets"
import { Checker } from "./RegistrationGuide"
import styles from "./RegistrationGuide.module.css"

type Props = {
  preview?: boolean
  app: ClientSecretStatus
  revision: string
  redirects: string[]
  request: typeof fetch
  close: () => void
  update: (result: ClientSecretsResponse) => void
  done: (result: ClientSecretsResponse, message: string) => void
}

const outcomes = {
  switch: "The new app is in use. Verify access before finishing the replacement.",
  back: "The previous app is in use again. Verify access.",
  discard: "Preparation discarded. The current app is unchanged.",
  finish: "Replacement finished. The previous pair is no longer available here.",
}

export default function AppReplacementDialog({ preview, app, revision, redirects, request, close, update, done }: Props) {
  const [impact, setImpact] = useState<AppImpact>()
  const [error, setError] = useState("")
  const [busy, setBusy] = useState(false)
  const [finish, setFinish] = useState(false)
  const heading = useRef<HTMLHeadingElement>(null)
  const warning = useRef<HTMLParagraphElement>(null)
  const customer = app.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
  const prepared = app.replacement?.preparedId
  const previous = app.replacement?.previousId
  const entering = !prepared && !previous
  const staff = app.key === "AZURE_AD_CLIENT_SECRET"
  const pending = app.replacement?.confirmBy
  const until = app.replacement?.provenUntil
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    if (!until) return
    const timer = setTimeout(() => setNow(Date.now()), Math.max(0, Date.parse(until) - Date.now()))
    return () => clearTimeout(timer)
  }, [until])
  const proven = until && Date.parse(until) > now
  const expiry = prepared ? app.replacement?.preparedExpiry : app.replacement?.previousExpiry
  const blocked = !staff && !customer && impact?.deviceOperations !== 0

  function fail(message: string) {
    setError(message)
    requestAnimationFrame(() => warning.current?.focus())
  }

  async function change(step: keyof typeof outcomes | "prepare" | "review", fields?: { clientId: string; value: string; expiresAt: string | null }) {
    if (busy) return
    setBusy(true)
    setError("")
    try {
      const response = await request(`/api/v1/admin/client-secrets/${app.key}/app/${step}`, {
        method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ expectedRevision: revision, ...fields }),
      })
      const data = await response.json()
      if (!response.ok) return fail(typeof data?.message === "string" && (!fields || !data.message.includes(fields.value))
        ? data.message : "Could not confirm the change. Reload App registrations.")
      if (step === "prepare" || step === "review") {
        update(data.settings)
        setImpact(data.impact)
        requestAnimationFrame(() => heading.current?.focus())
      } else if (staff && !preview && (step === "switch" || step === "back")) {
        window.location.replace("/msp/login?returnTo=/msp/settings/client-secrets")
      } else done(data.settings, outcomes[step])
    } catch {
      fail("Could not confirm the change. Reload App registrations before trying again.")
    } finally { setBusy(false) }
  }

  async function trial() {
    if (busy) return
    setBusy(true)
    setError("")
    try {
      const response = await request("/api/msp-app-trial", {
        method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ expectedRevision: revision }),
      })
      const data = await response.json()
      if (!response.ok) return fail(data.message || "Reload App registrations and try again.")
      if (preview) update(data.settings)
      else if (new URL(data.url).origin === "https://login.microsoftonline.com") window.location.assign(data.url)
      else fail("Check the Microsoft sign-in address and try again.")
    } catch { fail("Could not start the trial. Reload App registrations and try again.") }
    finally { setBusy(false) }
  }

  function prepare(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const form = event.currentTarget
    const data = new FormData(form)
    const clientId = String(data.get("clientId")).trim()
    const value = String(data.get("value")).trim()
    const expiresAt = secretExpiry(String(data.get("expiry")))
    const problem = customerAppProblem(clientId, value, expiresAt)
    if (problem) return fail(problem)
    if (clientId.toLowerCase() === app.clientId?.toLowerCase()) return fail("Enter a different client ID. To keep this app, choose Replace secret.")
    form.reset()
    void change("prepare", { clientId, value, expiresAt })
  }

  return <Modal title={entering ? "Replace app" : finish ? "Finish replacement" : previous ? "Manage replacement" : "Review replacement"}
    className={styles.dialog} description={CLIENT_SECRET_LABELS[app.key]} onClose={close} isBusy={busy}
    footer={<>
      <Button variant="ghost" disabled={busy} onClick={close}>Close</Button>
      {entering ? <Button type="submit" form="app-replacement" disabled={busy}>Check app</Button>
        : finish ? <Button disabled={busy} onClick={() => void change("finish")}>Finish replacement</Button>
        : <>
          {prepared && <Button variant="outline" disabled={busy} onClick={() => void change("discard")}>Discard preparation</Button>}
          {previous && !pending && <Button variant="outline" disabled={busy} onClick={() => { setFinish(true); setError(""); requestAnimationFrame(() => heading.current?.focus()) }}>Finish replacement</Button>}
          {pending ? null : !impact || blocked ? <Button disabled={busy} onClick={() => void change("review")}>Review impact</Button>
            : staff && !proven ? <Button disabled={busy} onClick={() => void trial()}>Start trial sign-in</Button>
            : <Button disabled={busy} onClick={() => void change(previous ? "back" : "switch")}>{previous ? "Restore previous app" : "Switch app"}</Button>}
        </>}
    </>}>
    <div className={styles.body}>
      {error && <p role="alert" ref={warning} tabIndex={-1} className="notice-banner notice-banner-error">{error}</p>}
      {busy && <p role="status">Checking app settings…</p>}
      {entering ? <form method="post" className="modal-form" id="app-replacement" onSubmit={prepare}>
        <p>Register a separate app in the same partner directory. Keep the current app and its secret working until you verify the new one.</p>
        {staff || customer ? <>
          <p>Expose api://&lt;client ID&gt;/access_as_user, add acct to access tokens and register each exact HTTPS Web redirect. Review delegated permissions and consent.</p>
          {staff ? <p>Use a single-tenant app. Create both staff roles and assign Partner Admin to your partner directory member account before the trial.</p>
            : <p>Use a multitenant app for organisations. Request v2 access tokens with amr containing mfa and no idtyp in user tokens.</p>}
        </> : <p>Use a web app from Partner Center App management. Only Azure usage or Microsoft invoice import needs the Microsoft Graph application permission PartnerBilling.Read.All.</p>}
        <label>New client (application) ID<Input name="clientId" required maxLength={36} disabled={busy} /></label>
        <label>New secret value<Input type="password" autoComplete="new-password" name="value" required maxLength={8192} disabled={busy} /></label>
        <label>Expiry date<Input name="expiry" required placeholder="DD.MM.YYYY" disabled={busy} /></label>
        <p>STYRIMP checks the app with Microsoft and saves the pair encrypted. You review the impact before switching.</p>
      </form> : <>
        <h4 ref={heading} tabIndex={-1}>{finish ? "Remove the option to go back?" : impact ? "Impact of switching apps" : "Current and proposed apps"}</h4>
        <p>Current client ID · <code>{app.clientId}</code></p>
        <p>{previous ? "Previous" : "New"} client ID · <code>{previous ?? prepared}</code></p>
        {finish ? <p>Verify {staff ? "staff sign-in" : customer ? "customer sign-in" : "a sync"} first. {staff && "After this step, recovery requires SSH."} STYRIMP will forget the previous pair for this replacement. Both registrations remain in Entra.</p> : <>
          {prepared && <p>Checked with Microsoft · Expires {formatDate(app.replacement?.preparedExpiry, "on an unknown date")}</p>}
          {staff && previous && <p>Previous secret expires {formatDate(expiry, "on an unknown date")}</p>}
          {staff && expiry && Date.parse(expiry) <= now + 30 * 86400000 && <p className="field-error-text">This secret expires within 30 days or has already expired. Check its date before switching.</p>}
          {(customer || staff) && prepared && <details><summary>Check manifest for the new app</summary><div className={styles.body}>
            <Checker app={{ ...app, clientId: prepared }} redirects={redirects} />
          </div></details>}
          {pending && <p>Waiting for an administrator to sign in by {formatDateTime(pending)}. Otherwise STYRIMP returns to the previous app.</p>}
          {impact && (staff ? <>
            <p>All {impact.staff ?? "known"} staff accounts must sign in again. Assign roles only to staff who should keep access. Customers stay signed in.</p>
            {impact.legacyStaff?.length ? <details open>
              <summary>Staff still using the old sign-in ID ({impact.legacyStaff.length})</summary>
              <p>Ask these people to sign in once before switching to keep their saved views and favourites. Review the impact again after they sign in.</p>
              <ul>{impact.legacyStaff.map((name, index) => <li key={index}>{name}</li>)}</ul>
            </details> : null}
            {impact.restrictedLegacyStaff?.length ? <details open>
              <summary>Restricted or customer-linked records ({impact.restrictedLegacyStaff.length})</summary>
              <p>Check Entra assignments. Members with a staff role on the {previous ? "previous" : "new"} app get a new staff record after the switch. The old restriction does not carry over.</p>
              <ul>{impact.restrictedLegacyStaff.map((name, index) => <li key={index}>{name}</li>)}</ul>
            </details> : null}
            <p>Sign-ins in the last 90 days · {impact.recentSignIns ?? "Not recorded"}</p>
            <p>Sign in once with the {previous ? "previous" : "new"} app. This checks your role and membership without creating a session. The trial tests only {window.location.host}.</p>
            {redirects.map(uri => <p key={uri}><code>{uri}</code> · {new URL(uri).host === window.location.host ? "Current address" : "Not tested by the trial"}</p>)}
            <p>If Microsoft shows an error page, check the redirect address and admin consent, then start again.</p>
            {proven && <><p role="status">Trial passed. {previous ? "Go back" : "Switch"} by {formatDateTime(until)}.</p>
              <Button variant="outline" disabled={busy} onClick={() => void trial()}>Repeat trial sign-in</Button></>}
            <p>{previous ? "Going back signs all staff out." : "Switching signs you out. Sign in as a partner administrator within 30 minutes or STYRIMP returns to the previous app."}</p>
          </> : customer ? <>
            <p>Customers with sign-in on · {impact.customers ?? "Unknown"}<br />Approved people · {impact.approved ?? "Unknown"}</p>
            <p>Everyone using organisation sign-in must sign in again. Verify consent for this app in each customer directory. Consent is not verified. Approvals and roles stay in place.</p>
          </> : <>
            <p>Customers · {impact.customers ?? "Unknown"}<br />Running device operations · {impact.deviceOperations ?? "Unknown"}<br />Device operations with an unknown result · {impact.unknownDeviceOperations ?? "Unknown"}</p>
            {impact.unknownDeviceOperations !== 0 && <p>Unknown results do not block the switch. Keep the previous app until you have checked those devices in Partner Center.</p>}
            <p>Syncs, device changes, Azure costs and invoices will use this app. Device write permissions · Not verified.</p>
            <p>Azure costs · {impact.costs == null ? "Unknown" : impact.costs ? "On" : "Off"}<br />Invoices · {impact.invoices == null ? "Unknown" : impact.invoices ? "On" : "Off"}</p>
            {blocked && <p className="field-error-text">Wait until the running device operations have finished, then review the impact again.</p>}
          </>)}
          <p>{previous ? "STYRIMP checks the previous pair before restoring it. Finish the replacement only after verifying access." : "After switching, you can go back until you finish the replacement."}</p>
        </>}
      </>}
    </div>
  </Modal>
}
