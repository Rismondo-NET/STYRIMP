import { redirect } from "next/navigation"
import { requirePageSession } from "@/lib/page-session"
import { buildLinks } from "@/lib/navigation"
import { viennaDayNumber } from "@/lib/datetime"
import { loadOptionalJson } from "@/lib/overview-loader"
import { CustomerReport, type ServiceReport } from "@/components/CustomerReport"

export const dynamic = "force-dynamic"
export const metadata = { title: "Service report" }

type Query = { customerId?: string | string[]; month?: string | string[] }

function reportMonths(now = Date.now()) {
  const today = new Date(viennaDayNumber(now) * 86_400_000)
  return Array.from({ length: 24 }, (_, i) =>
    new Date(Date.UTC(today.getUTCFullYear(), today.getUTCMonth() - i, 1)).toISOString().slice(0, 7))
}

export default async function ReportPage({ searchParams }: { searchParams: Promise<Query> }) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const { customerId, month } = await searchParams
  if (typeof customerId !== "string" || !/^[a-f\d]{8}(-[a-f\d]{4}){3}-[a-f\d]{12}$/i.test(customerId))
    redirect(buildLinks({ variant: "admin", roles: [] }).customers)

  const months = reportMonths()
  const selected = month ?? months[0]
  const valid = typeof selected === "string" && months.includes(selected)
  const report = valid ? await loadOptionalJson<ServiceReport>(
    `/api/v1/admin/customers/${customerId}/service-report?month=${selected}`) : null
  const back = buildLinks({ variant: "admin", roles: session.user.roles, customerId }).customer
  return <CustomerReport key={customerId + selected} customerId={customerId} signedInAt={session.user.signedInAt} back={back} months={months}
    selected={valid ? selected : months[0]} report={report?.data ?? null} invalid={!valid} />
}
