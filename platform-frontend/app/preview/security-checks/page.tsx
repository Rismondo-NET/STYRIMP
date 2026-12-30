import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import SecurityChecks, { type SecurityCheck } from "@/components/SecurityChecks"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

function check(id: string, name: string, result: SecurityCheck["result"], evidence: string, nextStep: string,
  destination: SecurityCheck["destination"], scope = "Installation"): SecurityCheck {
  return { id, name, result, evidence, nextStep, destination, scope, readAt: "2026-12-30T09:00:00Z" }
}

const rows = [
  check("requests", "Pending access requests", "Action needed", "2 waiting over 14 days.", "Review the oldest pending requests and approve or reject each one.", "accessRequests", "Customers: 4 · People: 6"),
  check("staff", "Staff sign-in secret", "Action needed", "Recorded expiry: 03.01.2027 12:00 UTC.", "Replace the secret before it expires.", "clientSecrets"),
  check("idle", "Unused API credentials", "Action needed", "1 unused for over 90 days.", "Revoke credentials that services no longer use.", "api", "Active API credentials: 3"),
  check("customer", "Customer sign-in secret", "Not known", "No confirmed expiry date.", "Check the app setup and record its expiry date.", "clientSecrets"),
  check("backup", "Latest backup", "Not known", "27.12.2026 03:00 UTC · Verified · Over 48 hours ago", "Run a backup and confirm that it passes verification.", "backups"),
  check("integration", "Partner Center secret", "Passed", "Recorded expiry: 10.09.2027 12:00 UTC.", "Replace the secret before it expires.", "clientSecrets"),
  check("mail", "Mail encryption", "Passed", "Mail requires an encrypted connection.", "Choose STARTTLS before sending mail.", "notifications"),
  check("recovery", "Access recovery", "Passed", "No recovery pause recorded.", "Review paused access before reopening it.", "recovery"),
  check("signins", "Approved customer accounts", "Passed", "0 last signed in over 90 days ago.", "Review approved accounts and suspend access people no longer need.", "accessRequests", "Customers: 8 · People: 24"),
  check("hooks", "Suspended customer webhooks", "Passed", "0 enabled, unexpired webhooks for suspended customers.", "Disable webhooks assigned to suspended customers.", "webhooks", "Suspended customers: 2"),
  check("unlimited", "API credentials without expiry", "Passed", "0 have no expiry date.", "Replace credentials that have no expiry with ones that expire.", "api", "Active API credentials: 3"),
]

export default function Preview() {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <PortalShell preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <SecurityChecks preview initial={rows} />
  </PortalShell>
}
