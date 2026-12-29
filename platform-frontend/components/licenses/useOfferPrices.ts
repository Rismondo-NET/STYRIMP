import { useEffect, useState } from "react"
import { offerPriceLabel, offerPricePath, schedulePrices, validQuantity, type OfferPrices, type OfferSelection } from "@/lib/billing"

export type PreviewPrices = (products: OfferSelection[]) => OfferPrices

/** Only the visible page's selected terms and the cart go to the separately authorized price endpoint. */
export function useOfferPrices(customerId: string | null | undefined, products: OfferSelection[], preview?: PreviewPrices) {
  const [loaded, setLoaded] = useState<{ path: string; prices: OfferPrices | null }>()
  const path = preview ? null : offerPricePath(customerId, products)

  useEffect(() => {
    if (path) return schedulePrices(path, prices => setLoaded({ path, prices }))
  }, [path])

  // The path includes customer, terms and quantities. A new selection invalidates the old answer immediately.
  const loading = Boolean(path) && loaded?.path !== path
  const prices = preview ? preview(products) : loaded?.path === path ? loaded.prices : undefined
  const label = (key: string, quantity: number) => !validQuantity(quantity) || prices === undefined
    ? null : offerPriceLabel(prices, key, quantity)
  return { prices, loading, label }
}
