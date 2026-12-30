import { useLayoutEffect, useRef, useState } from "react"
import { Button } from "@/components/ui/button"
import { favouriteKey, favouriteLimit, removalNotice, type FavouriteRef, type Removal } from "./favourites"

type Props = {
  items: readonly FavouriteRef[]
  /** Removes the entries and answers once for the whole run. */
  remove: (refs: readonly FavouriteRef[]) => Promise<Removal>
  /** Called with a short sentence after something was removed, for the page's status line. */
  announce: (message: string) => void
  /** Where focus goes when the last entry is gone and the list disappears. */
  fallback: () => void
}

/** Saved offers that have left the price list. They are not shown as stars, but they still count toward the limit. */
export function UnavailableFavourites({ items, remove, announce, fallback }: Props) {
  const [removing, setRemoving] = useState<ReadonlySet<string>>(new Set())
  // Bumped when a run has ended, so the focus is placed in the commit that shows the result and never on a timer.
  const [ended, setEnded] = useState(0)
  const panel = useRef<HTMLDetailsElement>(null)
  const list = useRef<HTMLUListElement>(null)
  const summary = useRef<HTMLElement>(null)
  const after = useRef<number | null>(null)

  useLayoutEffect(() => {
    if (after.current === null) return
    const index = after.current
    after.current = null
    // Move focus only when it was lost with the removed button. A person who went on to another field keeps it there.
    const active = document.activeElement
    if (active && active !== document.body && !panel.current?.contains(active)) return
    const buttons = list.current?.querySelectorAll<HTMLButtonElement>("button")
    if (buttons?.length) buttons[Math.min(Math.max(index, 0), buttons.length - 1)].focus()
    else if (summary.current?.isConnected) summary.current.focus()
    else fallback()
  }, [ended, items, fallback])

  if (!items.length) return null

  async function take(refs: readonly FavouriteRef[]) {
    const index = items.findIndex(item => item === refs[0])
    setRemoving(new Set(refs.map(favouriteKey)))
    const { removed } = await remove(refs)
    if (removed.length) announce(removalNotice(removed.length))
    after.current = index
    setRemoving(new Set())
    setEnded(count => count + 1)
  }

  const count = items.length
  return <details ref={panel} className="license-favourite-unavailable">
    <summary ref={summary}>{count} saved {count === 1 ? "favourite is" : "favourites are"} no longer in the price list</summary>
    <p>
      {count === 1 ? "It still counts" : "They still count"} toward the limit of {favouriteLimit} favourites for this customer.
      {" "}{count === 1 ? "Remove it if you do not need it." : "Remove the ones you do not need."} A license that returns to the price list can be starred again.
    </p>
    <ul ref={list} aria-label="Favourites that are no longer in the price list">
      {items.map(ref => {
        const id = ref.productId + ":" + ref.skuId
        return <li key={id}>
          <span className="detail-mono">{id}</span>
          <Button size="sm" variant="outline" disabled={removing.has(favouriteKey(ref))} aria-label={`Remove ${id} from favourites`} onClick={() => void take([ref])}>Remove</Button>
        </li>
      })}
    </ul>
    {count > 1 && <Button size="sm" variant="outline" disabled={removing.size > 0} onClick={() => void take(items)}>Remove all {count}</Button>}
  </details>
}
