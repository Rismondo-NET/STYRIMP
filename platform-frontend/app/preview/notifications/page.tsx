import { notFound } from "next/navigation"
import { previewScope } from "@/components/preview/fixtures"
import PortalShell from "@/components/PortalShell"
import Notifications from "@/components/Notifications"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string; customerId?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state, customerId } = await searchParams
  const configured = state !== "unconfigured"
  const failed = state === "failed"
  return <PortalShell {...previewScope(customerId)} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <Notifications preview initial={{
      renewalReminders: false, returnWindowReminders: false, renewalLeadDays: 30,
      customerEnabled: configured && state !== "off", logoPresent: false,
      brandName: state === "branded" ? "Example IT" : "", brandColor: state === "branded" ? "#164675" : "",
      brandFooter: state === "branded" ? "Contact your service desk for help with a request." : "",
      customerDeliveries: configured ? [
        { status: state === "waiting" ? "waiting" : failed ? "failed" : "sent", at: "2026-12-20T09:28:00Z" },
        { status: "sent", at: "2026-12-19T13:15:00Z" },
      ] : [],
      enabled: state !== "off", configured, jobsEnabled: state !== "jobs-off", passwordPresent: configured, nextTestAt: null,
      passwordChangedAt: configured ? "2026-12-19T10:00:00Z" : null,
      recipients: state !== "no-recipients" ? ["orders@example.test", "operations@example.test"] : [],
      host: configured ? "smtp.example.test" : "", port: 587, security: "starttls",
      username: configured ? "notifications" : "", from: configured ? "notifications@example.test" : "",
      setupMessage: configured ? null : "Enter the mail server host and sender email address below.",
      lastTest: failed ? { status: "sent", test: true, reason: null, at: "2026-12-20T09:00:00Z", sent: 2, total: 2 } : null,
      lastDelivery: configured ? {
        status: failed ? "failed" : state === "waiting" ? "waiting" : "sent", at: "2026-12-20T08:54:00Z",
        test: false, sent: failed || state === "waiting" ? 1 : 2, total: 2,
        reason: failed ? "The mail server refused the message. Check the address and server settings." : null,
      } : null,
    }} {...(state === "live" ? { preview: false } : {})} />
  </PortalShell>
}
