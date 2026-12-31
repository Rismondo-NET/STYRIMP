"use client"

import { createContext, useEffect, useState, type ReactNode } from "react"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { registrationDrafts } from "@/lib/registration-drafts"
import { SoftwareOverview, type SoftwareStatus } from "./Software"
import { AlertPreferences, useAlertPreferences } from "@/lib/silenced-alerts"

export const ConsoleUserId = createContext<string | undefined>(undefined)

export type OverviewSoftware = { id: string; partner: boolean; fixture?: SoftwareStatus; href?: string }
type Props = { software?: OverviewSoftware; userId?: string; preview: boolean; children: ReactNode }

export default function AlertProvider(props: Props) {
  const [client] = useState(() => new QueryClient())
  return <QueryClientProvider client={client}><Preferences {...props} /></QueryClientProvider>
}

function Preferences({ userId, preview, software, children }: Props) {
  const state = useAlertPreferences(userId, preview)
  // Someone else can sign in without a reload. The previous person's unsent drafts go then.
  useEffect(() => { if (userId) registrationDrafts.forUser(userId) }, [userId])
  return <ConsoleUserId.Provider value={preview ? "preview" : userId}>
    <AlertPreferences.Provider value={state}>
      {software ? <SoftwareOverview {...software}>{children}</SoftwareOverview> : children}
    </AlertPreferences.Provider>
  </ConsoleUserId.Provider>
}
