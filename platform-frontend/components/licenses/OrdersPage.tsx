"use client"

import { useRetryFocus } from "@/components/inventory/InventoryTable"
import { useState } from "react"
import { useRequestList } from "@/lib/use-request-list"
import { useSearchParams } from "next/navigation"
import { keepInAddress } from "@/lib/address"
import RequestsTable, { requestView, type RequestSender } from "./RequestsTable"

type Props = {
  userId: string
  audience: "admin" | "customer"
  customerId?: string
  requestId?: string
  newOrderHref?: string
  azure?: boolean
  allCustomers?: boolean
  send?: RequestSender
}

export default function OrdersPage({ userId, audience, customerId, requestId, newOrderHref, azure, allCustomers, send }: Props) {
  const [exportTarget, setExportTarget] = useState<HTMLDivElement | null>(null)
  const params = useSearchParams()
  const { view, setView, server } = useRequestList({ audience, customerId, azure, requestId, send },
    requestView({ status: params.get("status"), search: params.get("search"), type: params.get("type") }))
  const { surface, anchor, retry } = useRetryFocus(server)
  const [standing, setStanding] = useState(server.standing)
  if (server.denied && standing) setStanding(undefined)
  if (server.standing && server.standing !== standing) setStanding(server.standing)

  return <div ref={surface} className="portal-page-stack license-console-page">
    <header className="autopilot-page-header">
      <div>
        <h1 ref={anchor} tabIndex={-1} className="page-heading">Orders</h1>
        {standing && <div className="autopilot-stats" aria-live="polite">
          <span><b>{standing.waiting}</b> waiting for approval</span><span><b>{standing.approved}</b> {azure ? audience === "admin" ? "to order" : "waiting for your partner to order" : "approved"}</span>
        </div>}
      </div>
      {audience === "admin" && <div ref={setExportTarget} />}
      {newOrderHref && !allCustomers && <a className="ui-button ui-button-default ui-button-size-default" href={newOrderHref}>New order...</a>}
    </header>
    <p className="license-console-operational-note">{audience === "admin"
      ? "STYRIMP only records requests. A partner administrator orders in Partner Center."
      : "Your partner places the order after approval. Check the request for updates."}</p>
    {!allCustomers && server.failure && server.counts.all == null
      ? <div className="notice-banner notice-banner-error orders-retry" role="alert"><span>Requests could not be loaded.</span>
        <button type="button" className="ui-button ui-button-outline" onClick={() => retry()}>Try again</button>
      </div>
      : <RequestsTable userId={userId} azure={azure} audience={audience}
        server={server} exportTarget={exportTarget} requestId={requestId} view={view}
        onView={next => { setView(next); keepInAddress({ ...next, status: next.status === "open" ? "" : next.status }) }}
        allCustomers={allCustomers} send={send} />}
  </div>
}
