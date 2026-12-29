import { productIcon, symbols } from "./product-icons"

export function ProductMark({ title, category }: { title: string; category?: string }) {
  return <span className="license-console-product-mark" aria-hidden="true">
    <svg viewBox="0 0 24 24" width="30" height="30" fill="none" stroke="currentColor"
      strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round">
      <path d={symbols[productIcon(title, category)]} />
    </svg>
  </span>
}
