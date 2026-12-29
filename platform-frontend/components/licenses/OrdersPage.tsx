"use client"

import { useRequestList } from "@/lib/use-request-list"
import { useSearchParams } from "next/navigation"
import { keepInAddress } from "@/lib/address"
import { awaitsApproval } from "@/lib/dashboard-data"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import RequestsTable, { type RequestItem, type RequestSender } from "./RequestsTable"

type Props = {
  userId: string
  audience: "admin" | "customer"
  initialActions: RequestItem[] | null
  subscriptions?: LicenseSubscriptionSummaryItem[]
  requestId?: string
  newOrderHref?: string
  azure?: boolean
  allCustomers?: boolean
  finishedLimit?: number
  send?: RequestSender
}

export default function OrdersPage({ userId, audience, initialActions, subscriptions, requestId, newOrderHref, azure, allCustomers, finishedLimit, send }: Props) {
  const [actions, setActions, loaded] = useRequestList(initialActions)
  const params = useSearchParams()
  const waiting = actions.filter(awaitsApproval).length
  const approved = actions.filter(row => row.status === "approved").length

  return <div className="portal-page-stack license-console-page">
    <header className="autopilot-page-header">
      <div>
        <h1 className="page-heading">Orders</h1>
        {loaded && <div className="autopilot-stats" aria-live="polite">
          <span><b>{waiting}</b> waiting for approval</span><span><b>{approved}</b> to order</span>
        </div>}
      </div>
      {newOrderHref && !allCustomers && <a className="ui-button ui-button-default ui-button-size-default" href={newOrderHref}>New order...</a>}
    </header>
    <p className="license-console-operational-note">STYRIMP only records requests. A partner administrator orders in Partner Center.</p>
    {finishedLimit && <p className="license-console-operational-note">Showing the latest {finishedLimit} finished requests{requestId ? " and the linked request if available" : ""}. Choose a customer for the full history.</p>}
    {loaded ? <RequestsTable userId={userId} azure={azure} audience={audience} actions={actions} updateRequests={setActions} subscriptions={subscriptions}
      requestId={requestId} view={{ status: params.get("status"), search: params.get("search"), type: params.get("type"), keep: keepInAddress }} allCustomers={allCustomers} send={send} />
      : <div className="notice-banner notice-banner-error" role="alert">Requests could not be loaded. Reload the page to try again.</div>}
  </div>
}
