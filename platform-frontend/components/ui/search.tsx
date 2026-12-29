"use client"

import { useRef } from "react"
import { Search, X } from "lucide-react"

/** Keep the text cursor in the search field after clearing, including with a keyboard. */
export function SearchField({ label, placeholder, value, onChange, className }: {
  label: string
  placeholder: string
  value: string
  onChange: (value: string) => void
  className?: string
}) {
  const input = useRef<HTMLInputElement>(null)
  return <div className={className}>
    <div className="search-field">
      <Search aria-hidden="true" size={16} />
      <input className="ui-input" type="search" ref={input} aria-label={label} autoComplete="off" placeholder={placeholder}
        value={value} onChange={event => onChange(event.target.value)} />
      {value ? <button className="search-clear" type="button" aria-label="Clear search" onClick={() => {
        onChange("")
        input.current?.focus()
      }}><X size={16} aria-hidden="true" /></button> : null}
    </div>
  </div>
}

export function Match({ text, query }: { text: string; query: string }) {
  const words = query.trim().split(/\s+/).filter(Boolean).map(word => word.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"))
  if (!words.length) return text
  const parts = text.split(new RegExp(`(${words.join("|")})`, "gi"))
  return <>{parts.map((part, index) => index % 2 ? <mark key={index}>{part}</mark> : part)}</>
}
