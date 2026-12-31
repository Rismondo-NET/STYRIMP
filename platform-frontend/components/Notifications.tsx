"use client"

import { useCallback, useEffect, useLayoutEffect, useRef, useState } from "react"
import { Mail, Plus, Trash2 } from "lucide-react"
import NotificationBranding from "@/components/NotificationBranding"
import Webhooks from "@/components/Webhooks"
import SettingsNav from "@/components/SettingsNav"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { DiscardDialog } from "@/components/ui/discard-dialog"
import { useLeaveGuard } from "@/components/ui/useLeaveGuard"
import { useSaveRun } from "@/components/ui/useSaveRun"
import { Input } from "@/components/ui/input"
import { formatDateTime } from "@/lib/datetime"
import { formDiffers, rebase } from "@/lib/unsaved"
import { brandError, brandValues, type Branding, type CustomerDelivery, mailBlocker, mailServerChanged, type Delivery, formValues, needsNewPassword, notificationPath, recipientError, serverError, type NotificationForm, type NotificationSettings } from "@/lib/notifications"
import styles from "./Notifications.module.css"

export default function Notifications({ initial, preview = false }: { initial: NotificationSettings | null; preview?: boolean }) {
  return <section className={styles.page}>
    <h1 className="page-heading">Notifications</h1>
    <SettingsNav active="notifications" preview={preview} />
    {initial ? <Editor initial={initial} preview={preview} />
      : <p className="empty-panel" role="alert">Notification settings are unavailable. Reload the page to try again.</p>}
    <Webhooks preview={preview} jobsEnabled={initial?.jobsEnabled ?? false} />
  </section>
}

function DeliveryResult({ item }: { item: Delivery | CustomerDelivery }) {
  return <div>
    <p><Badge variant={item.status === "sent" ? "success" : item.status === "waiting" ? "pending" : "destructive"}>
      {{ sent: "Sent", waiting: "Waiting", failed: "Failed" }[item.status]}
    </Badge> {"sent" in item && <>{item.sent} of {item.total} accepted · </>}<time dateTime={item.at}>{formatDateTime(item.at)} Vienna</time></p>
    {"reason" in item && item.reason && <p>{item.reason}</p>}
  </div>
}

function Editor({ initial, preview }: { initial: NotificationSettings; preview: boolean }) {
  const [saved, setSaved] = useState(initial)
  const [form, setForm] = useState(() => formValues(initial))
  const [brand, setBrand] = useState(() => brandValues(initial))
  const [email, setEmail] = useState("")
  const [invalid, setInvalid] = useState("")
  const [error, setError] = useState("")
  const [notice, setNotice] = useState("")
  const [busy, setBusy] = useState<"save" | "test" | "logo" | null>(null)
  const [offline, setOffline] = useState(false)
  const [now, setNow] = useState(Date.now)
  const address = useRef<HTMLInputElement>(null)
  const password = useRef<HTMLInputElement>(null)
  // The typed password is cleared before its field goes away.
  const passwordField = useCallback((input: HTMLInputElement) => {
    password.current = input
    return () => { input.value = ""; password.current = null }
  }, [])
  const [passwordAction, setPasswordAction] = useState<"keep" | "replace" | "remove">("keep")
  // Only whether something was typed. The password itself stays in its field.
  const [passwordTyped, setPasswordTyped] = useState(false)
  // Someone else changed the mail server while a password was typed or about to be removed.
  const [moved, setMoved] = useState(false)
  const blocker = mailBlocker(saved)
  const requests = saved.requestDeliveries ?? (saved.lastDelivery && !saved.lastDelivery.test ? [saved.lastDelivery] : [])
  const lastTest = saved.lastTest ?? (saved.lastDelivery?.test ? saved.lastDelivery : null)
  const customers = saved.customerDeliveries ?? []
  const requestFailed = requests[0]?.status === "failed" || customers[0]?.status === "failed"
  const waiting = lastTest?.status === "waiting" || [...requests, ...customers].some(item => item.status === "waiting")
  const mailDirty = formDiffers(form, formValues(saved)) || Boolean(email.trim())
  const serverDirty = passwordAction !== "keep" || mailDirty
  const brandDirty = formDiffers(brand, brandValues(saved))
  const dirty = serverDirty || brandDirty
  const savedRef = useRef(saved)
  useLayoutEffect(() => { savedRef.current = saved }, [saved])
  const release = useCallback(() => setBusy(null), [])
  const { start, cancel } = useSaveRun(release)
  const discardEdits = useCallback(() => {
    cancel()
    setForm(formValues(savedRef.current))
    setBrand(brandValues(savedRef.current))
    setEmail("")
    setInvalid("")
    setPasswordAction("keep")
    setMoved(false)
    setError("")
    setNotice("")
  }, [cancel])
  // Choosing to set a password loses nothing until something is typed.
  const unsaved = mailDirty || brandDirty || passwordAction === "remove" || (passwordAction === "replace" && passwordTyped)
  // A running save holds the page: it can be two requests, and leaving in between would drop the rest.
  const { dialog, rememberField, keep, discard } = useLeaveGuard(unsaved, busy === "save", discardEdits)
  const cooldown = saved.nextTestAt && Date.parse(saved.nextTestAt) > now
  const testHint = dirty ? "Save your changes before sending a test."
    : !saved.configured ? "Configure the mail server before sending a test."
    : !saved.jobsEnabled ? "Turn on background jobs in Settings > General to send messages."
    : !saved.recipients.length ? "Add and save a recipient to send a test."
    : cooldown ? "Wait 30 seconds between test messages." : ""

  useEffect(() => {
    if (!saved.nextTestAt) return
    const delay = Date.parse(saved.nextTestAt) - Date.now()
    const timer = setTimeout(() => setNow(Date.now()), Math.max(0, delay) + 100)
    return () => clearTimeout(timer)
  }, [saved.nextTestAt])

  // Keep the result current without replacing edits or making preview requests.
  useEffect(() => {
    if (preview || busy) return
    const controller = new AbortController()
    let timer: ReturnType<typeof setTimeout>
    const poll = async () => {
      try {
        const response = await fetch(notificationPath, { cache: "no-store",
          signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]) })
        if (!response.ok) throw new Error()
        const latest: NotificationSettings = await response.json()
        if (controller.signal.aborted) return
        setForm(current => rebase(current, formValues(saved), formValues(latest)))
        setBrand(current => rebase(current, brandValues(saved), brandValues(latest)))
        setSaved(latest)
        if (passwordAction !== "keep" && mailServerChanged(saved, latest)) setMoved(true)
        setOffline(false)
      } catch {
        if (!controller.signal.aborted) setOffline(true)
      } finally {
        if (!controller.signal.aborted) timer = setTimeout(poll, delay)
      }
    }
    const delay = waiting ? 5000 : 30000
    timer = setTimeout(poll, delay)
    return () => { controller.abort(); clearTimeout(timer) }
  }, [preview, busy, waiting, saved, passwordAction])

  function change(values: Partial<NotificationForm>) {
    setForm({ ...form, ...values })
    setNotice("")
    setError("")
  }

  function changeBrand(next: Branding) {
    setBrand(next)
    setNotice("")
    setError("")
  }

  function addRecipient() {
    const value = email.trim()
    const problem = recipientError(value, form.recipients)
    setInvalid(problem)
    if (!problem) {
      change({ recipients: [...form.recipients, value] })
      setEmail("")
    }
    address.current?.focus()
  }

  async function submit(action: "save" | "test") {
    if (busy || (moved && passwordAction !== "keep")) return
    setError("")
    setNotice("")
    if (email.trim()) {
      setInvalid("Add this address to the list or clear the field before saving.")
      address.current?.focus()
      return
    }
    const signal = start()
    // Taken now, because the field is cleared when the form goes away. Every request checks the signal first.
    const secret = passwordAction === "replace" ? password.current?.value : undefined
    setBusy(action)
    const test = action === "test"
    let serverSaved = false
    let sent = false
    try {
      // Fields nobody changed here take what is saved now, which another administrator may have set.
      let current = saved, draft = form, draftBrand = brand
      if (!preview && !test) {
        const response = await fetch(notificationPath, { cache: "no-store",
          signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]) })
        if (signal.aborted) return
        if (!response.ok) throw new Error()
        current = await response.json()
        if (signal.aborted) return
        draft = rebase(form, formValues(saved), formValues(current))
        draftBrand = rebase(brand, brandValues(saved), brandValues(current))
        setForm(draft)
        setBrand(draftBrand)
        setSaved(current)
        if (passwordAction !== "keep" && mailServerChanged(saved, current)) { setMoved(true); return }
      }
      if (!test) {
        const issue = brandError(draftBrand) || serverError(draft)
        if (issue) { setError(issue); return }
        if (needsNewPassword(current, draft) && passwordAction === "keep") {
          setError("Enter the password again to change the server, port, security or username. To stop using a password, remove it before changing these fields.")
          return
        }
        if (passwordAction === "replace" && (!draft.username.trim() || !secret?.trim())) {
          setError("Enter both the username and the new password.")
          return
        }
      }
      let next: NotificationSettings
      sent = true
      if (preview) {
        const passwordPresent = passwordAction === "keep" ? saved.passwordPresent : passwordAction === "replace"
        const passwordChangedAt = passwordAction === "keep" ? saved.passwordChangedAt : new Date().toISOString()
        const setupMessage = !form.host ? "Enter the mail server host and sender email address below."
          : form.username && !passwordPresent ? "Set a password for this username or clear the username." : null
        const brandLogo = brand.removeLogo ? undefined : brand.brandLogo || saved.brandLogo
        next = { ...saved, ...form, ...brandValues(brand), logoPresent: Boolean(brandLogo), brandLogo, configured: !setupMessage, setupMessage, passwordPresent, passwordChangedAt }
        if (test) {
          next.lastDelivery = { status: "sent", test: true, reason: null, at: new Date().toISOString(),
            sent: form.recipients.length, total: form.recipients.length }
          next.nextTestAt = new Date(Date.now() + 30000).toISOString()
        }
      } else {
        const post = async (suffix: string, values: object) => {
          const response = await fetch(notificationPath + suffix, {
            method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
            body: JSON.stringify(values), signal: AbortSignal.timeout(15000),
          })
          const data = await response.json()
          // Left or discarded meanwhile. The request is out, but its answer changes nothing here.
          if (signal.aborted) return null
          if (!response.ok) {
            setError((serverSaved ? "Mail server and staff settings saved. " : "") +
              (data.message || "The request was refused. Check your settings and try again."))
            return null
          }
          return data
        }
        next = current
        if (test) {
          const data = await post("/test", {})
          if (!data) return
          next = { ...saved, nextTestAt: data.nextTestAt, lastDelivery: data.lastDelivery }
        } else {
          if (passwordAction !== "keep" || formDiffers(draft, formValues(current))) {
            next = await post("", { ...draft, revision: current.revision,
              password: secret, removePassword: passwordAction === "remove" })
            if (!next) return
            serverSaved = true
            draftBrand = rebase(draftBrand, brandValues(current), brandValues(next))
            setSaved(next)
            setForm(formValues(next))
            setBrand(draftBrand)
            setPasswordAction("keep")
          }
          if (formDiffers(draftBrand, brandValues(next))) {
            next = await post("/branding", draftBrand)
            if (!next) return
          }
        }
      }
      if (test) {
        next.requestDeliveries = requests
        next.lastTest = next.lastDelivery
      }
      setSaved(next)
      setForm(formValues(next))
      setBrand(brandValues(next))
      setPasswordAction("keep")
      setOffline(false)
      setNow(Date.now())
      setNotice(test ? (preview ? "Preview only. No email was sent." : "Test message queued.") : "Notification settings saved.")
    } catch {
      if (signal.aborted) return
      // Nothing was sent while the saved values could not be read.
      setError(serverSaved ? "Mail server and staff settings saved. Reload the page to check customer email and branding settings."
        : sent ? "The console could not confirm the change. Reload the page before trying again."
        : "The console could not read the current settings, so nothing was saved. Try again.")
    } finally {
      if (!signal.aborted) setBusy(null)
    }
  }

  return <div className={styles.stack} onFocusCapture={event => rememberField(event.target)}>
    <p role="status" className={`notice-banner ${blocker || offline || requestFailed ? "notice-banner-warning" : "notice-banner-info"}`}>
      {offline ? "Delivery status is unavailable. The console will check again."
        : blocker ? blocker : requestFailed ? "The latest email failed. Check recent deliveries below."
        : "Ready to send customer request emails. Use a test to check delivery."}
    </p>
    <div className={styles.columns}>
      <div className={styles.stack}>
        <section className={styles.panel} aria-labelledby="request-heading">
          <div className={styles.row}>
            <h2 id="request-heading">Staff notifications</h2>
            <label className={styles.toggle}>
              {form.enabled ? "On" : "Off"}
              <input type="checkbox" className="customers-switch" role="switch" aria-label="Email notifications for customer requests"
                checked={form.enabled} disabled={!!busy} onChange={event => change({ enabled: event.target.checked })} />
            </label>
          </div>
          <p>Email these recipients when someone requests portal access or a customer submits a license or Azure request. Requests recorded by partner staff are excluded.</p>
          <form onSubmit={event => { event.preventDefault(); addRecipient() }} noValidate>
            <label className="field-label" htmlFor="notification-recipient">Recipient email address</label>
            <div className={styles.add}>
              <Input ref={address} id="notification-recipient" type="email" autoComplete="off" maxLength={254}
                placeholder="orders@example.test" value={email} disabled={!!busy || (form.recipients.length >= 20 && !email)}
                aria-invalid={Boolean(invalid)} aria-describedby={invalid ? "recipient-error" : "recipient-count"}
                onChange={event => { setEmail(event.target.value); setInvalid(""); setNotice("") }} />
              <Button type="submit" variant="outline" disabled={!!busy || form.recipients.length >= 20}>
                <Plus size={16} aria-hidden />Add recipient
              </Button>
            </div>
            {invalid && <p id="recipient-error" className="field-error-text" role="alert">{invalid}</p>}
          </form>
          <p id="recipient-count" className="field-helper-text" role="status">{form.recipients.length} of 20 recipients</p>
          {form.recipients.length ? <ul className={styles.recipients} aria-label="Recipients">
            {form.recipients.map(item => <li className={styles.row} key={item}>
              <span>{item}</span>
              <Button variant="ghost" aria-label={`Remove ${item}`} disabled={!!busy} onClick={() => {
                change({ recipients: form.recipients.filter(value => value !== item) })
                setInvalid("")
                requestAnimationFrame(() => address.current?.focus())
              }}><Trash2 size={16} aria-hidden />Remove</Button>
            </li>)}
          </ul> : <p>Add at least one recipient to receive notifications.</p>}
        </section>
        <section className={styles.panel} aria-labelledby="reminder-heading">
          <h2 id="reminder-heading">License reminders</h2>
          <p>Both reminders are off by default. With Staff notifications on, each hourly check sends staff up to 20 new deadlines in one email. The earliest come first. A second email can include deferred reminders. Customers receive none.</p>
          <label className={styles.row}>
            Term ends and renewals
            <input type="checkbox" className="customers-switch" role="switch" checked={form.renewalReminders}
              disabled={!!busy} onChange={event => change({ renewalReminders: event.target.checked })} />
          </label>
          <label><span className="field-label">Days before term end for the first reminder (8–60)</span>
            <Input type="number" inputMode="numeric" min={8} max={60} value={form.renewalLeadDays || ""}
              disabled={!!busy} onChange={event => change({ renewalLeadDays: Number(event.target.value) })} />
          </label>
          <p>Further reminders arrive 7 days and 1 day before the last day, then on that day in Vienna. Open renewal requests have separate reminders.</p>
          <label className={styles.row}>
            Return windows
            <input type="checkbox" className="customers-switch" role="switch" checked={form.returnWindowReminders}
              disabled={!!busy} onChange={event => change({ returnWindowReminders: event.target.checked })} />
          </label>
          <p>Staff get a reminder 48 and 24 hours before the return window closes. See a sample under Email branding.</p>
        </section>
        <section className={styles.panel} aria-labelledby="customer-heading">
          <div className={styles.row}>
            <h2 id="customer-heading">Customer emails</h2>
            <label className={styles.toggle}>
              {brand.customerEnabled ? "On" : "Off"}
              <input type="checkbox" className="customers-switch" role="switch" aria-label="Email customers about request decisions"
                checked={brand.customerEnabled} disabled={!!busy} onChange={event => changeBrand({ ...brand, customerEnabled: event.target.checked })} />
            </label>
          </div>
          <p>Email the customer who submitted a license or Azure request when you approve, reject or complete it. The email includes your decision note.</p>
          <p className="field-helper-text">Only users with an email address from Microsoft Entra receive updates.</p>
        </section>
      </div>

      <form className={styles.panel} id="notification-server" aria-labelledby="server-heading" autoComplete="off"
        onSubmit={event => { event.preventDefault(); void submit("save") }} noValidate>
        <div className={styles.row}>
          <h2 id="server-heading">Mail server</h2>
          <Badge variant={saved.configured ? "success" : "neutral"}>{saved.configured ? "Configured" : "Not configured"}</Badge>
        </div>
        {saved.setupMessage && saved.setupMessage !== blocker && <p className="field-helper-text">{saved.setupMessage}</p>}
        <fieldset disabled={!!busy} className={styles.server}>
          <label><span className="field-label">SMTP host</span>
            <Input maxLength={253} placeholder="smtp.example.test" value={form.host} onChange={event => change({ host: event.target.value })} />
          </label>
          <label><span className="field-label">Port</span>
            <Input type="number" inputMode="numeric" min={1} max={65535} value={form.port || ""}
              onChange={event => change({ port: Number(event.target.value) })} />
          </label>
          <label><span className="field-label">Connection security</span>
            <select className="ui-input" value={form.security}
              onChange={event => change({ security: event.target.value === "none" ? "none" : "starttls" })}>
              <option value="starttls">STARTTLS</option><option value="none">None</option>
            </select>
          </label>
          <label><span className="field-label">Sender email address</span>
            <Input type="email" maxLength={254} placeholder="notifications@example.test" value={form.from}
              onChange={event => change({ from: event.target.value })} />
          </label>
          <label><span className="field-label">Username (optional)</span>
            <Input maxLength={254} value={form.username} onChange={event => change({ username: event.target.value })} />
          </label>
        </fieldset>
        {form.security === "none" && <p className="field-helper-text">Mail is unencrypted. Leave the username empty.</p>}
        <p className="field-helper-text">Password {saved.passwordPresent ? "stored" : "not stored"}
          {saved.passwordChangedAt && <> · Last changed <time dateTime={saved.passwordChangedAt}>{formatDateTime(saved.passwordChangedAt)} Vienna</time></>}</p>
        {passwordAction === "replace" && <label><span className="field-label">New SMTP password</span>
          <Input ref={passwordField} type="password" autoComplete="new-password" maxLength={1024} disabled={!!busy} autoFocus
            onChange={event => setPasswordTyped(Boolean(event.target.value))} />
        </label>}
        {passwordAction === "remove" && <p role="status">Saving settings will remove the password. Delivery will stop until you set a password or clear the username.</p>}
        {moved && passwordAction !== "keep" && <div role="alert" className="notice-banner notice-banner-warning">
          <p>Someone else changed the mail server. It is now {saved.host || "not set"}, port {saved.port}, {saved.security === "starttls" ? "STARTTLS" : "no encryption"}, {saved.username ? "username " + saved.username : "no username"}.{" "}
            {passwordAction === "replace" ? "Your password has not been sent." : "The password has not been removed."} Check the mail server fields before you continue.</p>
          <Button type="button" variant="outline" disabled={!!busy} onClick={() => setMoved(false)}>Use the server shown</Button>
        </div>}
        <div className={styles.actions}>
          {passwordAction === "keep" ? <>
            <Button type="button" variant="outline" disabled={!!busy || form.security !== "starttls"}
              onClick={() => { setPasswordAction("replace"); setPasswordTyped(false); setMoved(false); setError(""); setNotice("") }}>
              {saved.passwordPresent ? "Replace password" : "Set password"}
            </Button>
            {saved.passwordPresent && <Button variant="ghost" type="button" disabled={!!busy}
              onClick={() => { setPasswordAction("remove"); setMoved(false); setError(""); setNotice("") }}>Remove password</Button>}
          </> : <Button type="button" variant="outline" disabled={!!busy}
            onClick={() => { setPasswordAction("keep"); setMoved(false); setError("") }}>Cancel password change</Button>}
        </div>
      </form>
    </div>

    <NotificationBranding value={brand} change={changeBrand} savedLogo={saved.brandLogo} logoPresent={saved.logoPresent}
      busy={!!busy} preview={preview} converting={() => { setBusy("logo"); return start() }} converted={release} />
    <div className={styles.row}>
      <div role="status">{moved && passwordAction !== "keep" ? "Not saved. Check the notice about the mail server above."
        : notice || (dirty ? "Unsaved changes" : "")}</div>
      <Button type="submit" form="notification-server" disabled={!dirty || !!busy || (moved && passwordAction !== "keep")}>
        {busy === "save" ? "Saving settings…" : "Save settings"}
      </Button>
    </div>
    {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
    <div className={styles.columns}>
      <section className={styles.panel} aria-labelledby="request-deliveries">
        <h2 id="request-deliveries">Recent staff deliveries</h2>
        {requests.length ? requests.map((item, index) => <DeliveryResult key={index} item={item} />) : <p>No staff notifications yet.</p>}
      </section>
      <section className={styles.panel} aria-labelledby="customer-deliveries">
        <h2 id="customer-deliveries">Recent customer deliveries</h2>
        {customers.length ? customers.map((item, index) => <DeliveryResult key={index} item={item} />) : <p>No customer updates yet.</p>}
      </section>
    </div>
    <section className={styles.panel} aria-labelledby="delivery-heading">
      <div className={styles.row}>
        <h2 id="delivery-heading">Last test message</h2>
        <Button type="button" variant="outline" disabled={!!busy || Boolean(testHint)} aria-describedby="test-hint"
          onClick={() => void submit("test")}><Mail size={16} aria-hidden />{busy === "test" ? "Queuing test…" : "Send test message"}</Button>
      </div>
      <div role="status">
        {lastTest ? <DeliveryResult item={lastTest} /> : <p>No test messages yet.</p>}
      </div>
      <p className="field-helper-text" id="test-hint">{testHint || "The test goes to all saved recipients, even when notifications are off."}</p>
    </section>
    <DiscardDialog ref={dialog} keep={keep} discard={discard} />
  </div>
}
