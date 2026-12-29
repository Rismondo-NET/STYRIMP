import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import SettingsIndex from "@/components/SettingsIndex"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default function Preview() {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <PortalShell preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}><SettingsIndex preview /></PortalShell>
}
