"use client"

import { OverlayGuard } from "@/components/ui/overlay-guard"
import { createPortal } from "react-dom"
import { useRef, useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { CopyValue } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { formatDateTime } from "@/lib/datetime"
import { assignment, availableActions, changeRight, decisions, post, read, roles, type Action, type Guest, type Page, type Person, type SignInSettings } from "@/lib/access-requests"
import { ReadProblem } from "./CustomerSignIn"
import ChangeGrant from "./ChangeGrant"
import styles from "./Access.module.css"

export function roleLabel(person: Person) {
  return person.role ? roles[person.role]?.[0] ?? person.role : "No role"
}

type Props = {
  footer: HTMLDivElement | null
  person: Person
  request: typeof fetch
  settings: SignInSettings
  refresh: (person: Person) => Promise<void>
  busy: boolean
  setBusy: (value: boolean) => void
}

export default function Review({ footer, person, request, settings, refresh, busy, setBusy }: Props) {
  const feedback = useRef<HTMLParagraphElement>(null)
  const customer = settings.customers.find(c => c.id === person.customerId)
  const actions = availableActions(person, customer, settings.configured, busy)
  const [chosen, choose] = useState<Action>()
  const [role, setRole] = useState("")
  const [grant, setGrant] = useState<boolean>()
  const [kind, setKind] = useState("")
  const [guestId, setGuestId] = useState("")
  const [notice, setNotice] = useState("")
  const [uncertain, setUncertain] = useState(false)
  const action = chosen ?? (actions.includes("approve") ? "approve" : undefined)
  const approving = action === "approve"
  // Reject sits next to Approve in the footer.
  const others = actions.filter(a => a !== "approve" && !(approving && a === "reject"))
  const assigning = approving || action === "change-role"
  const guests = useQuery({ queryKey: ["access-guests", person.customerId], retry: false,
    enabled: approving && !person.userId && kind === "guest",
    queryFn: ({ signal }) => read<Guest[]>(request, "/" + person.customerId + "/guests", signal) })
  const guest = guests.data?.find(g => g.id === guestId)
  const needsGuest = approving && !person.userId && kind === "guest"
  const assigned = assigning ? assignment(person, action as "approve" | "change-role", role, grant) : undefined
  const valid = (!assigned || assigned.valid) && (!approving || person.userId || kind) &&
    (!needsGuest || (guest && !guest.suspendedAt && !guests.isError && !guests.isFetching))
  const previousGuest = person.wasGuest && !person.guestBlocked
  const name = person.displayName || person.email || person.objectId
  function reset() {
    choose(undefined)
    setRole("")
    setGrant(undefined)
    setKind("")
    setGuestId("")
  }
  async function decide(change: Action) {
    if (!valid || busy || !actions.includes(change)) return
    setBusy(true)
    setNotice("")
    try {
      const result = await post(request, `/api/v1/admin/customers/${person.customerId}/identities/${person.id}/${change}`, {
        expectedState: person.status, expectedRevision: person.revision,
        role: assigned?.role, mayRequestChanges: assigned?.mayRequestChanges, guestId: needsGuest ? guestId : undefined,
      })
      if (result.status === 403) {
        setNotice("Access denied. Sign in again as a partner administrator.")
        setUncertain(true)
        return
      }
      if (!result.ok && result.status !== 409) throw new Error()
      const current = (await read<Page>(request, "/requests?id=" + person.id)).items[0]
      if (!current) throw new Error()
      reset()
      await refresh(current)
      const now = `${current.status} · ${roleLabel(current)}`
      setNotice(result.ok ? `Decision saved. Current access: ${now}.${change === "approve" ? " STYRIMP does not email the person. Ask them to choose Check again or sign in again." : ""}`
        : current.revision !== person.revision
          ? `Another decision changed this request from ${person.status} · ${roleLabel(person)} to ${now}. Review it before trying again.`
          : (await result.json().catch(() => null))?.message ?? `This action is unavailable. Current access: ${now}. Check the customer status, guest and request limits.`)
    } catch {
      setUncertain(true)
      setNotice("Could not confirm the decision. Reload the page to check access before trying again.")
    } finally {
      setBusy(false)
      requestAnimationFrame(() => feedback.current?.focus())
    }
  }
  // A chosen action, a role or a guest, and a running save would be lost with the drawer.
  return <section className={styles.review} aria-label="Review access">
    <OverlayGuard busy={busy} dirty={Boolean(chosen || role || kind || guestId || grant !== undefined)} />
    {notice && <p ref={feedback} tabIndex={-1} className="notice-banner notice-banner-info" role="status">{notice}</p>}
    <dl>
      <div><dt>Account name and email supplied by the organisation</dt><dd>{person.displayName || "No name supplied"}</dd><dd>{person.email || "No email supplied"}</dd></div>
      <div><dt>Verified organisation · {person.customer}</dt><dd>{person.tenantId}<CopyValue label="tenant ID" value={person.tenantId} /></dd></div>
      <div><dt>Object ID</dt><dd>{person.objectId}<CopyValue label="object ID" value={person.objectId} /></dd></div>
      <div><dt>Requested · Vienna time</dt><dd>{formatDateTime(person.requestedAt)}</dd></div>
      <div><dt>Last sign-in · Vienna time</dt><dd>{formatDateTime(person.lastSignInAt, "Never")}</dd></div>
      <div><dt>Access for {person.customer}</dt><dd>{person.status} · {roleLabel(person)}</dd></div>
      <div><dt>{changeRight.label}</dt><dd>{person.mayRequestChanges ? "Yes" : "No"}</dd></div>
      <div><dt>Sign-in that controls access</dt><dd>{previousGuest ? "Guest sign-in · Entra roles" : person.userId
        ? "Customer sign-in · partner decision" : "No customer access granted"}</dd>
        {person.guestBlocked && <small>Guest sign-in is blocked.</small>}</div>
    </dl>
    {!settings.configured && <p>STYRIMP - Customer Portal is missing. Decisions are unavailable.</p>}
    {customer?.paused && <p>Access is paused after a restore.</p>}
    {customer?.status !== "active" && <p>The customer is suspended.</p>}
    {!customer?.enabled && <p>Customer sign-in is off. Approved roles apply when it is turned on.</p>}
    {busy ? <p role="status">Saving decision…</p> : !uncertain && <>
      {!chosen && others.length > 0 && <div className={styles.actions}>{others.map(a =>
        <Button key={a} variant="outline" onClick={() => { choose(a); setNotice("") }}>{decisions[a][0]}</Button>)}</div>}
      {action && actions.includes(action) && <>
        {assigning && <fieldset><legend>Choose one role for {person.customer}</legend>
          {Object.entries(roles).map(([key, [title, detail]]) => <label key={key}>
            <input type="radio" name="role" checked={(role || (action === "change-role" ? person.role : "")) === key} onChange={() => setRole(key)} />
            <span>{title}<small>{detail}</small></span>
          </label>)}
        </fieldset>}
        {assigned && <ChangeGrant checked={assigned.mayRequestChanges} onChange={setGrant} />}
        {approving && !person.userId && <fieldset><legend>Does this person already sign in as a guest?</legend>
          <label><input type="radio" name="account" checked={kind === "new"} onChange={() => { setKind("new"); setGuestId("") }} />New person</label>
          <label><input type="radio" name="account" checked={kind === "guest"} onChange={() => setKind("guest")} />Existing guest of {person.customer}</label>
          {needsGuest && (guests.error ? <ReadProblem error={guests.error} retry={guests.refetch} /> : !guests.data
            ? <p role="status">Loading guests…</p> : !guests.data.length ? <p>No unlinked guests found for this customer.</p>
            : <><p>Email is only a hint. Verify the guest’s identity separately before transferring access.</p>
              <select className="ui-input" aria-label="Existing guest" value={guestId} onChange={e => setGuestId(e.target.value)}>
                <option value="">Choose a guest</option>{guests.data.map(g => <option key={g.id} value={g.id} disabled={!!g.suspendedAt}>{g.suspendedAt && "Suspended · "}{g.displayName} · {g.email} · {g.entraOid}</option>)}
              </select>{guests.data.some(g => g.suspendedAt) && <p>Reinstate a suspended guest before linking, or choose New person to approve without a link.</p>}{guest && <p>Guest object ID · {guest.entraOid}</p>}</>)}
        </fieldset>}
        {approving && person.userId && <p>This request is already linked to the previous {person.wasGuest ? "guest" : "customer"} account.</p>}
        {approving && (needsGuest || previousGuest) && <p className="notice-banner notice-banner-warning">Approval blocks guest sign-in. A guest who is also partner staff loses staff access until you return them to guest sign-in.</p>}
        <p>{name} · {person.customer}. {decisions[action][1]}</p>
        {footer && createPortal(<>
          {!chosen && actions.includes("reject") && <Button variant="outline" onClick={() => { choose("reject"); setNotice("") }}>Reject</Button>}
          {chosen && <Button variant="outline" onClick={reset}>Cancel</Button>}
          <Button disabled={!valid} variant={["reject", "suspend", "revoke", "return-to-guest"].includes(action) ? "destructive" : "default"}
            onClick={() => decide(action)}>{chosen ? "Confirm · " : ""}{approving ? "Approve" : decisions[action][0]}</Button>
        </>, footer)}
      </>}
    </>}
  </section>
}
