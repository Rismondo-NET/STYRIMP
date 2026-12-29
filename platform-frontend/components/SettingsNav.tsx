"use client"

import { useSearchParams } from "next/navigation"
import { ChevronLeft } from "lucide-react"
import { buildConsoleLinks } from "@/lib/navigation"
import { settingGroup, settingLink, type SettingKey } from "@/lib/settings-catalogue"

/** The way back to all settings and the neighbours in the same group. */
export default function SettingsNav({ active, preview = false }: { active: SettingKey; preview?: boolean }) {
  const links = buildConsoleLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: useSearchParams().get("customerId"), preview })
  return <div className="settings-path">
    <a className="summary-link" href={links.settings}><ChevronLeft aria-hidden="true" />All settings</a>
    <nav className="autopilot-workspace-tabs link-tabs" aria-label="Settings">
      {settingGroup(active).items.map(({ key, label }) => <a key={key} href={settingLink(links, key)} aria-current={key === active ? "page" : undefined}>{label}</a>)}
    </nav>
  </div>
}
