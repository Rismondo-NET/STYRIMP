import { useRef, useState } from "react"
import { Button } from "@/components/ui/button"
import { favouriteKey, favouriteLimit, type FavouriteRef } from "./favourites"

type Props = {
  items: readonly FavouriteRef[]
  remove: (ref: FavouriteRef) => Promise<boolean>
  /** Called with a short sentence after something was removed, for the page's status line. */
  announce: (message: string) => void
  /** Where focus goes when the last entry is gone and the list disappears. */
  fallback: () => void
}

/** Saved offers that have left the price list. They are not shown as stars, but they still count toward the limit. */
export function UnavailableFavourites({ items, remove, announce, fallback }: Props) {
  const [removing, setRemoving] = useState<ReadonlySet<string>>(new Set())
  const list = useRef<HTMLUListElement>(null)
  const summary = useRef<HTMLElement>(null)
  if (!items.length) return null

  async function take(refs: readonly FavouriteRef[]) {
    const index = items.findIndex(item => item === refs[0])
    setRemoving(new Set(refs.map(favouriteKey)))
    let removed = 0
    for (const ref of refs) if (await remove(ref)) removed++
    setRemoving(new Set())
    if (removed) announce(removed === 1 ? "Removed from favourites." : `Removed ${removed} favourites.`)
    // The button that had focus is gone. Keep focus inside the list, or hand it on when nothing is left.
    requestAnimationFrame(() => {
      const buttons = list.current?.querySelectorAll<HTMLButtonElement>("button")
      if (buttons?.length) buttons[Math.min(Math.max(index, 0), buttons.length - 1)].focus()
      else if (summary.current?.isConnected) summary.current.focus()
      else fallback()
    })
  }

  const count = items.length
  return <details className="license-favourite-unavailable">
    <summary ref={summary}>{count} saved {count === 1 ? "favourite is" : "favourites are"} no longer in the price list</summary>
    <p>
      {count === 1 ? "It still counts" : "They still count"} toward the limit of {favouriteLimit} favourites for this customer.
      {" "}Remove {count === 1 ? "it" : "the ones"} you do not need. A license that returns to the price list can be starred again.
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
