"use client"

import { useId, useSyncExternalStore } from "react"
import { Monitor, Moon, Sun } from "lucide-react"
import { cn } from "@/lib/utils"

const THEME_STORAGE_KEY = "styrimp-theme"
type ThemePreference = "light" | "dark" | "system"

const options = [
  { value: "light", label: "Light", icon: Sun },
  { value: "dark", label: "Dark", icon: Moon },
  { value: "system", label: "System", icon: Monitor },
] as const

function readPreference(): ThemePreference {
  const explicit = document.documentElement.dataset.theme
  return explicit === "light" || explicit === "dark" ? explicit : "system"
}

function applyPreference(preference: ThemePreference) {
  // Without data-theme, color-scheme follows the operating system, also when it changes later.
  if (preference === "system") delete document.documentElement.dataset.theme
  else document.documentElement.dataset.theme = preference
}

function subscribe(onChange: () => void) {
  const observer = new MutationObserver(onChange)
  observer.observe(document.documentElement, { attributes: true, attributeFilter: ["data-theme"] })
  function onStorage(event: StorageEvent) {
    if (event.key !== THEME_STORAGE_KEY && event.key !== null) return
    applyPreference(event.newValue === "light" || event.newValue === "dark" ? event.newValue : "system")
  }
  window.addEventListener("storage", onStorage)
  return () => { observer.disconnect(); window.removeEventListener("storage", onStorage) }
}

export default function ThemeToggle({ className }: { className?: string }) {
  const name = useId()
  const preference = useSyncExternalStore<ThemePreference>(subscribe, readPreference, () => "system")
  function choose(next: ThemePreference) {
    applyPreference(next)
    try { window.localStorage.setItem(THEME_STORAGE_KEY, next) } catch { /* The choice still applies when storage is unavailable. */ }
  }
  return <fieldset className={cn("appearance-control", className)}>
    <legend className="sr-only">Appearance</legend>
    {options.map(({ value, label, icon: Icon }) => <label key={value} className="appearance-option" title={label}>
      <input type="radio" name={name} value={value} checked={preference === value} onChange={() => choose(value)} aria-label={label} />
      <span className="appearance-icon"><Icon aria-hidden="true" /></span>
    </label>)}
  </fieldset>
}
