"use client"

import { useState, useTransition } from "react"
import { useRequestPages } from "./useRequestPages"
import { useRequestList } from "@/lib/use-request-list"
import { useRouter, useSearchParams } from "next/navigation"
import { keepInAddress } from "@/lib/address"
import { awaitsApproval } from "@/lib/dashboard-data"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import RequestsTable, { requestView, type RequestItem, type RequestSender } from "./RequestsTable"

type Props = {
  userId: string
  audience: "admin" | "customer"
  initialActions: RequestItem[] | null
  subscriptions?: LicenseSubscriptionSummaryItem[]
  requestId?: string
  newOrderHref?: string
  azure?: boolean
  allCustomers?: boolean
  send?: RequestSender
}

export default function OrdersPage({ userId, audience, initialActions, subscriptions, requestId, newOrderHref, azure, allCustomers, send }: Props) {
  const router = useRouter()
  const [retrying, startRetry] = useTransition()
  const [actions, setActions, loaded] = useRequestList(initialActions, allCustomers ? null : undefined)
  const [exportTarget, setExportTarget] = useState<HTMLDivElement | null>(null)
  const params = useSearchParams()
  const [view, setView] = useState(() => requestView({ status: params.get("status"), search: params.get("search"), type: params.get("type") }))
  const server = useRequestPages(Boolean(allCustomers), view, requestId, send)
  const waiting = server ? server.counts.pending_approval : actions.filter(awaitsApproval).length
  const approved = server ? server.counts.approved : actions.filter(row => row.status === "approved").length

  return <div className="portal-page-stack license-console-page">
    <header className="autopilot-page-header">
      <div>
        <h1 className="page-heading">Orders</h1>
        {(server ? waiting != null : loaded) && <div className="autopilot-stats" aria-live="polite">
          <span><b>{waiting}</b> waiting for approval</span><span><b>{approved}</b> {audience === "admin" ? "to order" : "waiting for your partner to order"}</span>
        </div>}
      </div>
      {server && <div ref={setExportTarget} />}
      {newOrderHref && !allCustomers && <a className="ui-button ui-button-default ui-button-size-default" href={newOrderHref}>New order...</a>}
    </header>
    <p className="license-console-operational-note">{audience === "admin"
      ? "STYRIMP only records requests. A partner administrator orders in Partner Center."
      : "Your partner places the order after approval. Check the request for updates."}</p>
    {loaded || server ? <RequestsTable userId={userId} azure={azure} audience={audience} actions={server?.items ?? actions} updateRequests={setActions} subscriptions={subscriptions}
      server={server} exportTarget={exportTarget} requestId={requestId} view={{ ...view, keep: next => { setView(requestView(next)); keepInAddress(next) } }} allCustomers={allCustomers} send={send} />
      : <div className="notice-banner notice-banner-error orders-retry" role="alert"><span>Requests could not be loaded.</span>
        <button type="button" className="ui-button ui-button-outline" disabled={retrying} onClick={() => startRetry(() => router.refresh())}>
          {retrying ? "Loading orders…" : "Try again"}
        </button>
      </div>}
  </div>
}
