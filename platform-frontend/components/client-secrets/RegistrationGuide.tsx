import { useEffect, useRef, useState, type ReactNode } from "react"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { CLIENT_SECRET_LABELS, type ClientSecretStatus } from "@/types/client-secrets"
import { checkManifest, graphScopes, manifestLimit, oversized, roles, type Report } from "@/lib/client-secrets/manifest"
import styles from "./RegistrationGuide.module.css"

type Props = {
  app: ClientSecretStatus
  redirects: string[]
  missingHosts: string[]
  general: string
  customerSignIn: string
}

function Value({ label, value }: { label: string; value: string }) {
  return <div className={styles.value}><span>{label}</span><code>{value}</code><CopyValue value={value} label={label + " " + value} /></div>
}

type Step = { title: string; content: ReactNode }

function setupSteps({ app, redirects, missingHosts, general, customerSignIn }: Props): Step[] {
  const partner = app.key === "PARTNER_CENTER_CLIENT_SECRET"
  const customer = app.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
  const name = CLIENT_SECRET_LABELS[app.key]
  const target = customer ? "the customer portal" : "STYRIMP"
  const register = { title: partner ? "Register in Partner Center" : "Register in your partner directory", content: <>
    {partner ? <p>As Global Administrator of a direct-bill partner or indirect provider, open Partner Center &gt; Settings &gt; Account settings &gt; App management. Choose Add new web app. For a shared app, agree with its owners before choosing Add key. Keep its name, account type and existing keys. Copy the App ID and Key now. Find the App ID in Entra ID &gt; App registrations.</p>
      : <p>In Entra ID &gt; App registrations, choose New registration. Use a separate app for each purpose. Leave Redirect URI empty for now.</p>}
    <Value label="Suggested name" value={name} />
    {!partner && <Value label="Account type" value={customer ? "Multiple Entra ID tenants" : "Single tenant"} />}
    {app.tenantId && <Value label="Tenant ID" value={app.tenantId} />}
    {app.clientId ? <Value label="Saved client ID" value={app.clientId} /> : <p>No client ID saved yet. Copy the Application (client) ID from Overview.</p>}
  </> }
  if (partner) return [register,
    { title: "Check app-only access", content: <>
      <p>App management registers the web app. Keep its generated settings. STYRIMP needs no redirect, exposed scope, app roles, delegated permissions or Entra consent for Partner Center.</p>
      <p>Only for Azure costs, open API permissions &gt; Add a permission &gt; Microsoft Graph &gt; Application permissions. A Privileged Role Administrator or Global Administrator grants consent in the partner directory.</p>
      <Value label="Optional application permission" value="PartnerBilling.Read.All" />
    </> },
    { title: "Enter the key in STYRIMP", content: <>
      <p>Give the installer the same tenant ID as MSP, the App ID, Key and expiry from Entra &gt; Certificates &amp; secrets. Later, use Replace secret on this card for a new key.</p>
    </> },
  ]
  return [register,
    { title: "Expose an API", content: <>
      <p>Choose Add beside Application ID URI and accept the default. Add a scope, select Admins only and enable it.</p>
      {app.clientId ? <Value label="Application ID URI" value={"api://" + app.clientId} /> : <p>Use api:// followed by the new client ID.</p>}
      <Value label="Scope name" value="access_as_user" />
      <Value label="Admin consent display name" value={"Use " + target} />
      <Value label="Admin consent description" value={"Sign in to " + target + " and call its API as the signed-in user"} />
    </> },
    { title: customer ? "Set access token claims" : "Set the staff claim and create app roles", content: <>
      {customer ? <>
        <p>In Manifest, set api.requestedAccessTokenVersion to 2. Add these claims to optionalClaims.accessToken. Keep other claims except idtyp. Email is optional for updates. Approve roles in STYRIMP.</p>
        <Value label="Token version" value="2" />
        {["acct", "amr", "email"].map(value => <Value key={value} label="Access token claim" value={value} />)}
      </> : <>
        <p>In Token configuration, choose Add optional claim, select Access and add acct. Leave the token version unchanged.</p>
        <Value label="Access token claim" value="acct" />
        <p>In App roles, create each enabled role for Users/Groups only. Values are case-sensitive.</p>
        {roles.map(value => <Value key={value} label={value.replace(".", " ").replace(/([a-z])([A-Z])/g, "$1 $2")} value={value} />)}
      </>}
    </> },
    { title: "Add Web redirects", content: <>
      <p>Open Authentication &gt; Add Redirect URI &gt; Web. Add each address exactly. Leave both implicit grants and public client flows off.</p>
      {redirects.map(uri => <Value key={uri} label="Web redirect URI" value={uri} />)}
      {(!redirects.length || missingHosts.length > 0) && <p>{!redirects.length ? "Console address unavailable." : "Optional hosts not configured · " + missingHosts.join(", ") + "."} Check <a className="summary-link" href={general}>Settings &gt; General</a>.</p>}
    </> },
    { title: "Grant delegated permissions", content: <>
      <p>Open API permissions &gt; Add a permission. Remove User.Read if no other integration uses it. Select Delegated permissions for both APIs.</p>
      {Object.keys(graphScopes).map(value => <Value key={value} label="Microsoft Graph" value={value} />)}
      <Value label="My APIs · this app" value="access_as_user" />
      <p>A Cloud Application Administrator grants admin consent in the partner directory. {customer ? "Each customer administrator also grants consent using the customer’s link." : "In Enterprise apps, require assignment and assign Partner Admin to two administrators under Users and groups."}</p>
    </> },
    { title: "Enter the credentials in STYRIMP", content: <>
      <p>Open Certificates &amp; secrets &gt; Client secrets &gt; New client secret. Copy the Value immediately and note its expiry. {customer
        ? <>Enter the client ID, Value and expiry in <a className="summary-link" href={customerSignIn}>Settings &gt; Customer sign-in</a>.</>
        : "Enter the tenant ID, client ID, Value and expiry in the installer."} Later, use Replace secret on this card.</p>
      {!customer && <p>For a different staff app, choose Replace app. Assign each staff member a role and run a trial sign-in with your own administrator account. Keep both apps working until an administrator has signed in after the switch.</p>}
    </> },
  ]
}

/** Wide screens show the chosen step beside the list. Narrow ones show all steps below each other, without the list. */
function Steps({ steps, current, choose }: { steps: Step[]; current: number; choose: (step: number) => void }) {
  const section = useRef<HTMLElement>(null)
  // The list keeps the focus. The button below a step disappears with it, so the focus moves to the next heading.
  const advanced = useRef(false)
  useEffect(() => {
    section.current?.closest(".modal-content")?.scrollTo(0, 0)
    if (advanced.current) section.current?.querySelector("h4")?.focus({ preventScroll: true })
    advanced.current = false
  }, [current])
  return <div className={styles.split}>
    <nav className={styles.steps} aria-label="Setup steps">
      <ol>{steps.map((step, index) => <li key={step.title}>
        <button type="button" aria-current={index === current ? "step" : undefined} onClick={() => choose(index)}><span>{index + 1}</span>{step.title}</button>
      </li>)}</ol>
    </nav>
    <div className={styles.body}>
      {steps.map((step, index) => <section key={step.title} ref={index === current ? section : undefined} className={index === current ? undefined : styles.other}>
        <h4 tabIndex={-1}>{index + 1} · {step.title}</h4>
        {step.content}
        {index + 1 < steps.length && <div className={styles.next}><Button size="sm" variant="outline" onClick={() => { advanced.current = true; choose(index + 1) }}>Next: {steps[index + 1].title}</Button></div>}
      </section>)}
    </div>
  </div>
}

export function Checker({ app, redirects }: Pick<Props, "app" | "redirects">) {
  const [report, setReport] = useState<Report>()
  const pending = useRef(0)
  async function inspect(source: File | string) {
    const current = ++pending.current
    try {
      const result = typeof source !== "string" && source.size > manifestLimit ? { rows: [], error: oversized }
        : checkManifest(typeof source === "string" ? source : await source.text(), app, redirects)
      if (current === pending.current) setReport(result)
    } catch {
      if (current === pending.current) setReport({ rows: [], error: "Cannot read this file. Download the manifest again." })
    }
  }
  const rows = report && !report.error ? report.rows : []
  const matches = rows.filter(row => row.status === "Matches")
  const count = (status: string) => rows.filter(row => row.status === status).length
  const [changes, separate, hints] = groups.map(([status]) => count(status))
  const summary = [`${changes || "No"} ${changes === 1 ? "change" : "changes"} needed`, separate && `${separate} to check separately`,
    hints && `${hints} ${hints === 1 ? "hint" : "hints"}`].filter(Boolean).join(" · ")
  return <div className={styles.checker}>
    <div className={styles.body}>
      <p>In Entra ID &gt; App registrations, open the app’s Manifest and download Microsoft Graph JSON. The check runs here in your browser. Nothing is sent or saved. It compares configuration only and cannot verify access.</p>
      <label>Paste manifest JSON to check it immediately (up to 1 MiB)
        <textarea className="ui-textarea" rows={2} autoComplete="off" spellCheck={false} value="" onChange={() => {}} onDrop={event => event.preventDefault()} placeholder="Paste here. The text stays hidden."
          onPaste={event => { event.preventDefault(); void inspect(event.clipboardData.getData("text/plain")) }} />
      </label>
      <label>Or choose a JSON file
        <Input type="file" accept=".json,application/json" onChange={event => {
          const file = event.target.files?.[0]
          event.target.value = ""
          if (file) void inspect(file)
        }} />
      </label>
    </div>
    <div className={styles.body}>
      <div role="status">
        {report?.warning && <p className="notice-banner notice-banner-warning">{report.warning}</p>}
        {report?.error ? <p className="field-error-text">{report.error}</p>
          : report ? <h4>{summary}</h4> : <p className={styles.empty}>The result appears here after you paste or choose a manifest.</p>}
      </div>
      {groups.map(([status, title]) => {
        const found = rows.filter(row => row.status === status)
        return !!found.length && <section key={status}>
          <h4 className={status === "Needs a change" ? "field-error-text" : undefined}>{title}</h4>
          <dl className={styles.findings}>{found.map(row => <div key={row.name + row.detail}><dt>{row.name}</dt><dd>{row.detail}</dd></div>)}</dl>
        </section>
      })}
      {!!matches.length && <details><summary>{matches.length} {matches.length === 1 ? "setting matches" : "settings match"}</summary>
        <ul>{matches.map(row => <li key={row.name}>{row.name}</li>)}</ul></details>}
    </div>
  </div>
}

const groups = [["Needs a change", "Needs a change"], ["Check separately", "Check separately"], ["Hint", "Hints"]] as const

export default function RegistrationGuide(props: Props) {
  const [view, setView] = useState<"guide" | "check">()
  const [step, setStep] = useState(0)
  const guide = view === "guide"
  const name = CLIENT_SECRET_LABELS[props.app.key]
  return <>
    <Button size="sm" variant="outline" aria-label={"Show setup for " + name} onClick={() => setView("guide")}>Show setup</Button>
    <Button size="sm" variant="outline" aria-label={"Check manifest for " + name} onClick={() => setView("check")}>Check manifest</Button>
    {view && <Modal dismissible key={view} className={`${styles.dialog} ${styles.wide}`} title={guide ? "Set up app" : "Check manifest"} description={name} onClose={() => setView(undefined)}
      footer={<><Button variant="ghost" onClick={() => setView(undefined)}>Close</Button>
        <Button onClick={() => setView(guide ? "check" : "guide")}>{guide ? "Check manifest" : "Show setup"}</Button></>}>
      {guide ? <Steps steps={setupSteps(props)} current={step} choose={setStep} /> : <Checker {...props} />}
    </Modal>}
  </>
}
