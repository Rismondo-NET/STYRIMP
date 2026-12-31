import { notFound } from "next/navigation"
import { previewScope } from "@/components/preview/fixtures"
import PortalShell from "@/components/PortalShell"
import GeneralSettings from "@/components/GeneralSettings"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ customerId?: string; state?: string; pending?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { customerId, state, pending } = await searchParams
  return <PortalShell {...previewScope(customerId)} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <GeneralSettings preview={state !== "live"} initial={{
      values: { customerHostname: "customers.example.test", externalHostname: "access.example.test", deviceChanges: false, backgroundJobs: true },
      dnsNames: ["console.example.test", "access.example.test", "customers.example.test"], version: "0.4.19", consoleAddress: "https://console.example.test",
      revision: "preview", lastResult: null, pending: Boolean(pending), recovering: false,
    }} />
  </PortalShell>
}
