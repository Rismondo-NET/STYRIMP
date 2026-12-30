import { useRef, useState } from "react"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import Modal from "@/components/ui/modal"
import { CLIENT_SECRET_LABELS, type ClientSecretStatus } from "@/types/client-secrets"
import { checkManifest, graphScopes, manifestLimit, oversized, roles, summarize, type Report } from "@/lib/client-secrets/manifest"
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

function Steps({ app, redirects, missingHosts, general, customerSignIn }: Props) {
  const partner = app.key === "PARTNER_CENTER_CLIENT_SECRET"
  const customer = app.key === "CUSTOMER_PORTAL_CLIENT_SECRET"
  const name = CLIENT_SECRET_LABELS[app.key]
  const target = customer ? "the customer portal" : "STYRIMP"
  return <>
    <section>
      <h4>1 · {partner ? "Register in Partner Center" : "Register in your partner directory"}</h4>
      {partner ? <p>As Global Administrator of a direct-bill partner or indirect provider, open Partner Center &gt; Settings &gt; Account settings &gt; App management. Choose Add new web app. For a shared app, agree with its owners before choosing Add key. Keep its name, account type and existing keys. Copy the App ID and Key now. Find the App ID in Entra ID &gt; App registrations.</p>
        : <p>In Entra ID &gt; App registrations, choose New registration. Use a separate app for each purpose. Leave Redirect URI empty for now.</p>}
      <Value label="Suggested name" value={name} />
      {!partner && <Value label="Account type" value={customer ? "Multiple Entra ID tenants" : "Single tenant"} />}
      {app.tenantId && <Value label="Tenant ID" value={app.tenantId} />}
      {app.clientId ? <Value label="Saved client ID" value={app.clientId} /> : <p>No client ID saved yet. Copy the Application (client) ID from Overview.</p>}
    </section>
    {partner ? <>
      <section><h4>2 · Check app-only access</h4>
        <p>App management registers the web app. Keep its generated settings. STYRIMP needs no redirect, exposed scope, app roles, delegated permissions or Entra consent for Partner Center.</p>
        <p>Only for Azure costs, open API permissions &gt; Add a permission &gt; Microsoft Graph &gt; Application permissions. A Privileged Role Administrator or Global Administrator grants consent in the partner directory.</p>
        <Value label="Optional application permission" value="PartnerBilling.Read.All" />
      </section>
      <section><h4>3 · Enter the key in STYRIMP</h4>
        <p>Give the installer the same tenant ID as MSP, the App ID, Key and expiry from Entra &gt; Certificates &amp; secrets. Later, use Replace secret on this card for a new key.</p>
      </section>
    </> : <>
      <section><h4>2 · Expose an API</h4>
        <p>Choose Add beside Application ID URI and accept the default. Add a scope, select Admins only and enable it.</p>
        {app.clientId ? <Value label="Application ID URI" value={"api://" + app.clientId} /> : <p>Use api:// followed by the new client ID.</p>}
        <Value label="Scope name" value="access_as_user" />
        <Value label="Admin consent display name" value={"Use " + target} />
        <Value label="Admin consent description" value={"Sign in to " + target + " and call its API as the signed-in user"} />
      </section>
      <section><h4>3 · {customer ? "Set access token claims" : "Set the staff claim and create app roles"}</h4>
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
      </section>
      <section><h4>4 · Add Web redirects</h4>
        <p>Open Authentication &gt; Add Redirect URI &gt; Web. Add each address exactly. Leave both implicit grants and public client flows off.</p>
        {redirects.map(uri => <Value key={uri} label="Web redirect URI" value={uri} />)}
        {(!redirects.length || missingHosts.length > 0) && <p>{!redirects.length ? "Console address unavailable." : "Optional hosts not configured · " + missingHosts.join(", ") + "."} Check <a className="summary-link" href={general}>Settings &gt; General</a>.</p>}
      </section>
      <section><h4>5 · Grant delegated permissions</h4>
        <p>Open API permissions &gt; Add a permission. Remove User.Read if no other integration uses it. Select Delegated permissions for both APIs.</p>
        {Object.keys(graphScopes).map(value => <Value key={value} label="Microsoft Graph" value={value} />)}
        <Value label="My APIs · this app" value="access_as_user" />
        <p>A Cloud Application Administrator grants admin consent in the partner directory. {customer ? "Each customer administrator also grants consent using the customer’s link." : "In Enterprise apps, require assignment and assign Partner Admin to two administrators under Users and groups."}</p>
      </section>
      <section><h4>6 · Enter the credentials in STYRIMP</h4>
        <p>Open Certificates &amp; secrets &gt; Client secrets &gt; New client secret. Copy the Value immediately and note its expiry. {customer
          ? <>Enter the client ID, Value and expiry in <a className="summary-link" href={customerSignIn}>Settings &gt; Customer sign-in</a>.</>
          : "Enter the tenant ID, client ID, Value and expiry in the installer."} Later, use Replace secret on this card.</p>
      </section>
    </>}
  </>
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
  const result = report && !report.error ? summarize(report, app.key) : undefined
  return <>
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
    <div role="status">
      {report?.warning && <p className="notice-banner notice-banner-warning">{report.warning}</p>}
      {report?.error ? <p className="field-error-text">{report.error}</p> : result && <h4>{result.headline}</h4>}
    </div>
    {result?.groups.map(group =>
      <section key={group.level} className={styles.group} data-level={group.level} aria-label={group.title}>
        <h4 className={group.level === "blocks" ? styles.blocks : undefined}>{group.title} · {group.rows.length}</h4>
        <p className={styles.intro}>{group.intro}</p>
        {group.rows.map(row => <div key={row.name + row.detail} className={styles.finding}>
          <h5>{row.first ? "Review first · " : ""}{row.name}</h5>
          <p>{row.detail}</p>
        </div>)}
      </section>)}
    {!!result?.separate.length && <section>
      <h4>Check separately</h4>
      {result.separate.map(row => <p key={row.name + row.detail}><span className={styles.label}>{row.name}</span> · {row.detail}</p>)}
    </section>}
    {!!result?.matches.length && <details><summary>{result.matches.length} {result.matches.length === 1 ? "setting matches" : "settings match"}</summary>
      <ul>{result.matches.map(row => <li key={row.name}>{row.name}</li>)}</ul></details>}
  </>
}

export default function RegistrationGuide(props: Props) {
  const [view, setView] = useState<"guide" | "check">()
  const guide = view === "guide"
  const name = CLIENT_SECRET_LABELS[props.app.key]
  return <>
    <Button size="sm" variant="outline" aria-label={"Show setup for " + name} onClick={() => setView("guide")}>Show setup</Button>
    <Button size="sm" variant="outline" aria-label={"Check manifest for " + name} onClick={() => setView("check")}>Check manifest</Button>
    {view && <Modal dismissible key={view} className={styles.dialog} title={guide ? "Set up app" : "Check manifest"} description={name} onClose={() => setView(undefined)}
      footer={<><Button variant="ghost" onClick={() => setView(undefined)}>Close</Button>
        <Button onClick={() => setView(guide ? "check" : "guide")}>{guide ? "Check manifest" : "Show setup"}</Button></>}>
      <div className={styles.body}>{guide ? <Steps {...props} /> : <Checker {...props} />}</div>
    </Modal>}
  </>
}
