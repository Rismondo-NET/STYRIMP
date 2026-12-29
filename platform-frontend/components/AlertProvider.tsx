"use client"

import { createContext, useState, type ReactNode } from "react"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { AlertPreferences, useAlertPreferences } from "@/lib/silenced-alerts"

export const ConsoleUserId = createContext<string | undefined>(undefined)

type Props = { userId?: string; preview: boolean; children: ReactNode }

export default function AlertProvider(props: Props) {
  const [client] = useState(() => new QueryClient())
  return <QueryClientProvider client={client}><Preferences {...props} /></QueryClientProvider>
}

function Preferences({ userId, preview, children }: Props) {
  const state = useAlertPreferences(userId, preview)
  return <ConsoleUserId.Provider value={preview ? "preview" : userId}>
    <AlertPreferences.Provider value={state}>{children}</AlertPreferences.Provider>
  </ConsoleUserId.Provider>
}
