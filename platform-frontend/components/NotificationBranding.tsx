"use client"

import { useEffect, useRef, useState } from "react"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { brandError, encodeLogo, notificationPath, type Branding } from "@/lib/notifications"
import { previewMessage } from "./preview/notification-message"
import styles from "./Notifications.module.css"

type Props = {
  value: Branding
  change: (value: Branding) => void
  savedLogo?: string
  logoPresent: boolean
  preview: boolean
  busy: boolean
  /** Blocks the form while a logo is read. The signal is aborted when the result may no longer be applied. */
  converting: () => AbortSignal
  converted: () => void
}

export default function NotificationBranding({ value, change, savedLogo, logoPresent, preview, busy, converting, converted }: Props) {
  const file = useRef<HTMLInputElement>(null)
  const [issue, setIssue] = useState("")
  const [license, setLicense] = useState(false)
  const [message, setMessage] = useState<{ subject: string; html: string }>()
  const [error, setError] = useState("")
  const validation = brandError(value)
  const logo = value.brandLogo || (logoPresent && !value.removeLogo)

  useEffect(() => {
    if (validation) return
    const controller = new AbortController()
    const timer = setTimeout(async () => {
      try {
        if (preview) setMessage(previewMessage(value, savedLogo, license))
        else {
          const response = await fetch(notificationPath + (license ? "/preview?sample=license" : "/preview"), {
            method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" },
            body: JSON.stringify(value), signal: AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]),
          })
          if (!response.ok) throw new Error()
          const next = await response.json()
          if (!controller.signal.aborted) setMessage(next)
        }
        if (!controller.signal.aborted) setError("")
      } catch {
        if (!controller.signal.aborted) setError("Could not load the email preview. Check your connection and edit a field to try again.")
      }
    }, 300)
    return () => { controller.abort(); clearTimeout(timer) }
  }, [value, validation, preview, savedLogo, license])

  async function pick(image: File) {
    setIssue("")
    const signal = converting()
    try {
      const brandLogo = await encodeLogo(image)
      if (!signal.aborted) change({ ...value, brandLogo, removeLogo: undefined })
    }
    catch { if (!signal.aborted) setIssue("Could not read the logo. Choose a PNG, JPEG, WebP or SVG image and try again.") }
    finally { if (!signal.aborted) converted() }
  }

  return <section className={styles.panel} aria-labelledby="branding-title">
    <div className={styles.row}>
      <h2 id="branding-title">Email branding</h2>
      <Button type="button" variant="ghost" disabled={busy} onClick={() => {
        setIssue("")
        change({ customerEnabled: value.customerEnabled, brandName: "", brandColor: "", brandFooter: "", removeLogo: logoPresent || undefined })
      }}>Reset to default</Button>
    </div>
    <div className={styles.columns}>
      <fieldset className={styles.brand} disabled={busy}>
        <p>These details appear on staff, customer and test emails. Empty fields use the STYRIMP defaults.</p>
        <div className={styles.actions}>
          <input ref={file} type="file" hidden accept="image/png,image/jpeg,image/webp,image/svg+xml" aria-label="Logo file"
            onChange={event => {
              const image = event.target.files?.[0]
              event.target.value = ""
              if (image) void pick(image)
            }} />
          <Button type="button" variant="outline" onClick={() => file.current?.click()}>{logo ? "Replace logo" : "Choose logo"}</Button>
          {logo && <Button type="button" variant="ghost" onClick={() => {
            setIssue("")
            change({ ...value, brandLogo: undefined, removeLogo: logoPresent || undefined })
          }}>Remove logo</Button>}
        </div>
        <p className="field-helper-text">PNG, JPEG, WebP or SVG. The browser converts it to a PNG that fits 180 × 40 pixels in the email.</p>
        {issue && <p className="field-error-text" role="alert">{issue}</p>}
        <label><span className="field-label">Brand name</span>
          <Input maxLength={60} placeholder="STYRIMP" value={value.brandName} onChange={event => change({ ...value, brandName: event.target.value })} />
        </label>
        <div>
          <label className="field-label" htmlFor="header-color">Header colour</label>
          <div className={styles.color}>
            <Input type="color" aria-label="Pick header colour" value={/^#[a-f0-9]{6}$/i.test(value.brandColor) ? value.brandColor : "#0f2033"}
              onChange={event => change({ ...value, brandColor: event.target.value })} />
            <Input id="header-color" placeholder="#0f2033" maxLength={7} value={value.brandColor}
              onChange={event => change({ ...value, brandColor: event.target.value })} />
          </div>
        </div>
        <label><span className="field-label">Footer text</span>
          <Input maxLength={300} value={value.brandFooter} placeholder="Optional" onChange={event => change({ ...value, brandFooter: event.target.value })} />
        </label>
      </fieldset>
      <div className={styles.sample}>
        <h3>Live preview</h3>
        <label><span className="field-label">Sample email</span>
          <select className="ui-input" value={license ? "license" : "test"} onChange={event => {
            setMessage(undefined)
            setLicense(event.target.value === "license")
          }}>
            <option value="test">Test message</option>
            <option value="license">License reminders</option>
          </select>
        </label>
        {validation || error ? <p role="alert" className="field-error-text">{validation || error}</p>
          : message ? <>
            <p className="field-helper-text">{message.subject}</p>
            <iframe data-license={license} title="Email preview" sandbox="" srcDoc={message.html} />
          </> : <p role="status">Preparing email preview…</p>}
      </div>
    </div>
  </section>
}
