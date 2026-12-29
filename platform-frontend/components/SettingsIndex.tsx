"use client"

import { useState } from "react"
import { useSearchParams } from "next/navigation"
import { ChevronRight } from "lucide-react"
import { Input } from "@/components/ui/input"
import { buildConsoleLinks } from "@/lib/navigation"
import { filterSettings, settingLink } from "@/lib/settings-catalogue"

export default function SettingsIndex({ preview = false }: { preview?: boolean }) {
  const [query, setQuery] = useState("")
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: useSearchParams().get("customerId"), preview })
  const groups = filterSettings(query)
  return <div className="portal-page-stack">
    <header className="portal-page-title"><h1>Settings</h1>
      <Input type="search" className="settings-search" aria-label="Search settings" placeholder="Search settings" value={query} onChange={event => setQuery(event.target.value)} />
    </header>
    <nav className="settings-index" aria-label="Settings">
      {groups.map(group => <section key={group.label} className="overview-panel">
        <h2>{group.label}</h2>
        <ul>{group.items.map(item => <li key={item.key}><a href={settingLink(links, item.key)}>
          <strong>{item.label}</strong><span>{item.detail}</span><ChevronRight aria-hidden="true" />
        </a></li>)}</ul>
      </section>)}
    </nav>
    <p role="status">{groups.length ? "" : "No matching setting. Try a shorter search."}</p>
  </div>
}
