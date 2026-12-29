"use client"

import { useState } from "react"
import FlytimpSettings from "@/components/FlytimpSettings"
import PortalShell from "@/components/PortalShell"
import { createCustomerFixtureRequest } from "./customer-request"
import { softwareCustomers } from "./fixtures"
import { buildClientSecretsFixture } from "./client-secrets-request"

export default function FlytimpPreview({ customerId }: { customerId?: string }) {
  const [request] = useState(() => createCustomerFixtureRequest(softwareCustomers, {}))
  return <PortalShell customers={softwareCustomers} customerId={customerId} preview previewClientSecrets={buildClientSecretsFixture()}
    variant="admin" active="settings" me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <FlytimpSettings preview userId="preview" request={request} />
  </PortalShell>
}
