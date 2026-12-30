"use client"

import { useId, useState, type FormEvent } from "react"
import { X } from "lucide-react"
import { Button } from "@/components/ui/button"
import { OverlayGuard } from "@/components/ui/overlay-guard"
import { addTag, maxTagLength, maxTags, removeTag, sameTags, suggestTags, type TagUse } from "@/lib/customer-tags"
import styles from "./CustomerTags.module.css"

/** Small neutral labels. Partner staff only: nothing in the customer portal shows them. */
export function TagList({ tags, empty = "No tags" }: { tags: readonly string[]; empty?: string }) {
  return tags.length ? <ul className={styles.tags} aria-label="Tags">{tags.map(tag => <li key={tag} className={styles.tag}>{tag}</li>)}</ul>
    : <span className={styles.none}>{empty}</span>
}

type EditorProps = {
  customer: { id: string; name: string; tags: string[] }
  suggestions: TagUse[]
  request: typeof fetch
  saved: (tags: string[]) => void
  /** Someone else saved these tags since editing began. */
  current: (tags: string[]) => void
  close: () => void
}

/** Edits the tags of one customer. Removing a tag undoes adding it. The API saves the list in one step. */
export function TagEditor({ customer, suggestions, request, saved, current, close }: EditorProps) {
  // The list as it was when editing began. The API refuses a save when someone else changed it in the meantime.
  const [original, setOriginal] = useState(customer.tags)
  const [draft, setDraft] = useState(customer.tags)
  const [typed, setTyped] = useState("")
  const [problem, setProblem] = useState("")
  const [busy, setBusy] = useState(false)
  const field = useId()
  const hint = useId()
  const changed = !sameTags(draft, original)
  const typedText = typed.trim()
  const offered = suggestTags(suggestions, draft, typedText)

  function add(text: string) {
    const result = addTag(draft, text, suggestions.map(entry => entry.name))
    if (result.error !== null) return setProblem(result.error)
    setDraft(result.tags)
    setTyped("")
    setProblem("")
  }

  async function save(event: FormEvent) {
    event.preventDefault()
    if (typedText) return add(typedText)
    if (!changed || busy) return
    setBusy(true)
    setProblem("")
    try {
      const response = await request(`/api/v1/admin/customers/${encodeURIComponent(customer.id)}/tags`, {
        method: "PUT", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ tags: draft, original }),
      })
      const body = await response.json().catch(() => null)
      if (response.ok && Array.isArray(body?.tags)) return saved(body.tags)
      if (response.status === 409 && Array.isArray(body?.tags)) {
        setOriginal(body.tags)
        current(body.tags)
        return setProblem(`The tags changed in the meantime. This customer now has ${body.tags.length ? body.tags.join(", ") : "no tags"}. Saving replaces them with your list. Cancel keeps them.`)
      }
      setProblem(typeof body?.message === "string" ? body.message : "Could not save the tags. Try again.")
    } catch {
      setProblem("Could not reach STYRIMP. Check your connection and try again.")
    } finally {
      setBusy(false)
    }
  }

  return <form className={styles.editor} onSubmit={save} aria-label={`Edit tags for ${customer.name}`}>
    <OverlayGuard busy={busy} dirty={changed || typedText.length > 0} />
    <label htmlFor={field}>Add a tag</label>
    <div className={styles.entry}>
      <input id={field} className="ui-input" value={typed} maxLength={maxTagLength * 2} autoComplete="off" enterKeyHint="done"
        aria-describedby={hint} aria-invalid={problem ? true : undefined} disabled={busy || draft.length >= maxTags}
        onChange={event => { setTyped(event.target.value); setProblem("") }}
        onKeyDown={event => {
          // Enter adds the text. Another Enter, with nothing typed, saves the list.
          if (event.key === "Enter" && typedText) { event.preventDefault(); add(typedText) }
        }} />
      <Button type="button" variant="outline" disabled={busy || !typedText || draft.length >= maxTags} onClick={() => add(typedText)}>Add tag</Button>
    </div>
    <p id={hint} className={styles.hint}>{draft.length} of {maxTags} tags. Up to {maxTagLength} characters each. Only partner staff see tags.</p>
    {offered.length > 0 && <div role="group" aria-label="Tags in use" className={styles.suggestions}>
      <span>In use</span>
      {offered.map(({ name }) => <button key={name} type="button" className={styles.suggestion} disabled={busy || draft.length >= maxTags}
        onClick={() => add(name)}>{name}</button>)}
    </div>}
    <ul className={styles.chosen} aria-label="Tags on this customer">
      {draft.length ? draft.map(tag => <li key={tag} className={styles.tag}>{tag}
        <button type="button" aria-label={`Remove tag ${tag}`} disabled={busy} onClick={() => { setDraft(removeTag(draft, tag)); setProblem("") }}><X size={14} aria-hidden="true" /></button>
      </li>) : <li className={styles.none}>No tags</li>}
    </ul>
    {problem && <p className="field-error-text" role="alert">{problem}</p>}
    <div className={styles.actions}>
      <Button type="submit" disabled={busy || !changed}>{busy ? "Saving tags..." : "Save tags"}</Button>
      <Button type="button" variant="outline" disabled={busy} onClick={close}>Cancel</Button>
    </div>
  </form>
}
