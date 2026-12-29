"use client"

import { useSearchParams } from "next/navigation"
import { useState } from "react"
import FlytimpSettings from "@/components/FlytimpSettings"
import PortalShell from "@/components/PortalShell"
import { createCustomerFixtureRequest } from "./customer-request"
import { softwareCustomers } from "./fixtures"
import { buildClientSecretsFixture } from "./client-secrets-request"

export default function FlytimpPreview({ customerId }: { customerId?: string }) {
  const inventory = useSearchParams().get("state") === "inventory"
  const [request] = useState(() => createCustomerFixtureRequest(inventory ? [...softwareCustomers,
    ...Array.from({ length: 125 }, (_, i) => ({ ...softwareCustomers[0], id: "connection-" + i,
      name: "Company " + String(i).padStart(3, "0"), tenantId: "tenant-" + i })),
  ] : softwareCustomers, {}))
  return <PortalShell customers={softwareCustomers} customerId={customerId} preview previewClientSecrets={buildClientSecretsFixture()}
    variant="admin" active="settings" me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <FlytimpSettings preview userId="preview" request={request} />
  </PortalShell>
}
