import { cache } from "react"
import { redirect } from "next/navigation"
import { requirePageSession } from "@/lib/page-session"
import { buildLinks } from "@/lib/navigation"
import { viennaDayNumber } from "@/lib/datetime"
import { loadOptionalJson } from "@/lib/overview-loader"
import { CustomerReport, type ServiceReport } from "@/components/CustomerReport"

export const dynamic = "force-dynamic"

type Query = { customerId?: string | string[]; month?: string | string[] }

function reportMonths(now = Date.now()) {
  const today = new Date(viennaDayNumber(now) * 86_400_000)
  return Array.from({ length: 24 }, (_, i) =>
    new Date(Date.UTC(today.getUTCFullYear(), today.getUTCMonth() - i, 1)).toISOString().slice(0, 7))
}

// Both the page and its metadata need the same authorized snapshot. React discards
// this cache at the end of each server request. Use primitive keys across both calls.
const readReport = cache(async (customerId: string | null, month: string | null) => {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  if (typeof customerId !== "string" || !/^[a-f\d]{8}(-[a-f\d]{4}){3}-[a-f\d]{12}$/i.test(customerId))
    redirect(buildLinks({ variant: "admin", roles: [] }).customers)

  const months = reportMonths()
  const selected = month ?? months[0]
  const valid = typeof selected === "string" && months.includes(selected)
  const report = valid ? await loadOptionalJson<ServiceReport>(
    `/api/v1/admin/customers/${customerId}/service-report?month=${selected}`) : null
  const back = buildLinks({ variant: "admin", roles: session.user.roles, customerId }).customer
  return { customerId, signedInAt: session.user.signedInAt, back, months,
    selected: valid ? selected : months[0], report: report?.data ?? null, invalid: !valid }
})

type Props = { searchParams: Promise<Query> }

async function load({ searchParams }: Props) {
  const { customerId, month } = await searchParams
  return readReport(typeof customerId === "string" ? customerId : null, Array.isArray(month) ? "" : month ?? null)
}

export async function generateMetadata(props: Props) {
  const { report, selected } = await load(props)
  return { title: report && report.month === selected
    ? { absolute: `${report.customer} - Service report ${report.month}` }
    : "Service report" }
}

export default async function ReportPage(props: Props) {
  const preview = await load(props)
  return <CustomerReport key={preview.customerId + preview.selected} {...preview} />
}
