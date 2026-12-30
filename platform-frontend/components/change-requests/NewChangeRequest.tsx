"use client"

import { useEffect, useId, useRef, useState } from "react"
import { Button } from "@/components/ui/button"
import { formatDateTime } from "@/lib/datetime"
import { rememberOpener, returnFocus } from "@/lib/opener"
import {
  textProblem, statusLabels, type ChangeStatus, draftComplete, draftProblems, groups, keyFor, kinds, kindsOf, maxName, maxNote, requestBody, toolRoot,
  type ChangeKind, type ChangeProduct, type Draft, type GroupKey,
} from "@/lib/change-requests"
import type { ChangeSender } from "./useChangePages"
import styles from "./ChangeRequests.module.css"

type Props = { customerId: string; send: ChangeSender; onClose: () => void; onRefused: () => void; onSent: (status: ChangeStatus) => void }
type Products = { state: "loading" } | { state: "failed" } | { state: "ready"; items: ChangeProduct[] }

export default function NewChangeRequest({ customerId, send, onClose, onRefused, onSent }: Props) {
  const ref = useRef<HTMLDialogElement>(null)
  const id = useId()
  const [group, setGroup] = useState<GroupKey>()
  const [kind, setKind] = useState<ChangeKind>()
  const [draft, setDraft] = useState<Draft>({})
  const [touched, setTouched] = useState<Record<string, boolean>>({})
  const [products, setProducts] = useState<Products>({ state: "loading" })
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  // One key per content: a retry after a lost answer must not create a second request.
  const key = useRef<{ signature: string; key: string }>(undefined)
  const wantsProduct = kind ? kinds[kind].fields.some(field => field.key === "productId") : false

  useEffect(() => {
    const dialog = ref.current
    const trigger = rememberOpener()
    dialog?.showModal()
    return () => { dialog?.close(); returnFocus(trigger) }
  }, [])

  useEffect(() => {
    if (!wantsProduct) return
    const controller = new AbortController()
    send(toolRoot("customer", customerId) + "/products", { cache: "no-store", signal: controller.signal })
      .then(async response => {
        if (!response.ok) throw new Error()
        setProducts({ state: "ready", items: await response.json() })
      })
      .catch(() => { if (!controller.signal.aborted) setProducts({ state: "failed" }) })
    return () => controller.abort()
  }, [wantsProduct, customerId, send])

  const problems = kind ? draftProblems(kind, draft) : {}
  const product = products.state === "ready" ? products.items.find(item => item.productId === draft.productId) : undefined
  const complete = Boolean(kind && draftComplete(kind, draft))
  const set = (field: keyof Draft, value: string) => { setError(""); setDraft(current => ({ ...current, [field]: value })) }

  async function submit() {
    if (!kind || !complete || busy) return
    key.current = keyFor(key.current, kind, draft, () => crypto.randomUUID())
    setBusy(true)
    setError("")
    try {
      const response = await send(toolRoot("customer", customerId), {
        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(requestBody(kind, draft, key.current.key)),
      })
      const data = await response.json().catch(() => null)
      if (response.ok && typeof data?.id === "string" && Object.hasOwn(statusLabels, data.status)) {
        key.current = undefined
        onSent(data.status)
      } else if (response.status >= 400 && response.status < 500) {
        setError(data?.message || "The request was not accepted. Check your entries and try again.")
        // A refusal can mean that access is gone. The list behind this dialog is read again.
        if (response.status === 401 || response.status === 403) onRefused()
      } else {
        setError("The request could not be confirmed. Send it again: STYRIMP will not create it twice.")
      }
    } catch {
      setError("The request could not be confirmed. Send it again: STYRIMP will not create it twice.")
    } finally {
      setBusy(false)
    }
  }

  return <dialog ref={ref} className={`modal-card ${styles.dialog}`} aria-labelledby={id}
    onCancel={event => { event.preventDefault(); if (!busy) onClose() }}>
    <form onSubmit={event => { event.preventDefault(); void submit() }} noValidate>
      <div className="modal-header"><h2 className="modal-title" id={id}>New change request</h2></div>
      <div className="modal-content">
        <fieldset>
          <legend>What is it about?</legend>
          <div className={styles.choices}>
            {groups.map(item => <label key={item.key} className={styles.choice}>
              <input type="radio" name="group" checked={group === item.key} onChange={() => { setGroup(item.key); setKind(undefined); setDraft({}); setTouched({}); setError("") }} />
              <span>{item.label}<small>{item.detail}</small></span>
            </label>)}
          </div>
        </fieldset>
        {group && <fieldset>
          <legend>What should change?</legend>
          <div className={styles.kinds}>
            {kindsOf(group).map(item => <label key={item} className={styles.choice}>
              <input type="radio" name="kind" checked={kind === item} onChange={() => { setKind(item); setDraft({ note: draft.note }); setTouched({}); setError("") }} />
              <span>{kinds[item].label}</span>
            </label>)}
          </div>
        </fieldset>}
        {kind && <>
          {kinds[kind].fields.map(field => {
            const fieldId = `${id}-${field.key}`
            const shown = touched[field.key] || (draft[field.key] ?? "").includes("@") ? problems[field.key] : ""
            const hint = field.key === "productId" ? undefined : field.key.endsWith("Name") ? undefined : "Use the full address, for example name@example.test."
            return <div className={styles.field} key={field.key}>
              <label className="field-label" htmlFor={fieldId}>{field.label}</label>
              {field.key === "productId"
                ? products.state === "failed" ? <p role="alert" className="field-error-text">The licenses could not be loaded. Close this window and try again.</p>
                  : <select id={fieldId} className="ui-input" value={draft.productId ?? ""} disabled={products.state === "loading"}
                    aria-describedby={`${fieldId}-help`} onChange={event => set("productId", event.target.value)}>
                    <option value="">{products.state === "loading" ? "Loading licenses..." : "Choose a license"}</option>
                    {products.state === "ready" && products.items.map(item => <option key={item.productId} value={item.productId}>{item.productTitle}</option>)}
                  </select>
                : <input id={fieldId} className="ui-input" value={draft[field.key] ?? ""} maxLength={field.key.endsWith("Name") ? maxName : 113}
                  type={field.key.endsWith("Address") ? "email" : "text"} inputMode={field.key.endsWith("Address") ? "email" : undefined}
                  autoComplete="off" spellCheck={false} aria-invalid={Boolean(shown)} aria-describedby={`${fieldId}-help`}
                  onBlur={() => setTouched(current => ({ ...current, [field.key]: true }))} onChange={event => set(field.key, event.target.value)} />}
              <span id={`${fieldId}-help`} className={shown ? "field-error-text" : "field-helper-text"} role={shown ? "alert" : undefined}>
                {shown || (field.key === "productId" ? (product
                  ? <>Owned: {product.ownedSeats}, read {formatDateTime(product.syncedAt)}. Free seats are not known to STYRIMP.</>
                  : products.state === "ready" && !products.items.length ? "No license with a known seat count. Ask your partner, or try again after the next sync."
                    : "Free seats are not known to STYRIMP.") : hint)}
              </span>
            </div>
          })}
          <div className={styles.field}>
            <label className="field-label" htmlFor={`${id}-note`}>Note (optional)</label>
            <textarea id={`${id}-note`} className="ui-textarea" value={draft.note ?? ""} maxLength={maxNote} aria-describedby={`${id}-note-help`}
              onChange={event => set("note", event.target.value)} />
            {textProblem(draft.note ?? "") && <span role="alert" className="field-error-text">{textProblem(draft.note ?? "")}</span>}
            <span id={`${id}-note-help`} className="field-helper-text">Do not enter passwords. Up to {maxNote} characters.</span>
          </div>
        </>}
        {error && <p role="alert" className="notice-banner notice-banner-error">{error}</p>}
      </div>
      <p className={`notice-banner notice-banner-info ${styles.promise}`}>Your partner makes this change by hand. Nothing changes in Microsoft 365 before that.</p>
      <div className="modal-footer">
        <Button type="button" variant="outline" disabled={busy} onClick={onClose}>Cancel</Button>
        <Button type="submit" disabled={!complete || busy}>{busy ? "Sending request..." : "Send request"}</Button>
      </div>
    </form>
  </dialog>
}
