export function softwareFixture(state?: string | null) {
  const attention = state === "calm" ? 0 : 1
  return {
    linked: true, baseUrl: "https://software.example.test", flytimpCustomerName: "Example workspace",
    showToCustomer: false, credentialExpiresAt: "2027-01-15", summaryAt: "2026-04-20T17:23:00Z",
    unavailable: state === "error", refreshing: false,
    summary: state === "empty" ? null : {
      total: 2, healthy: 2 - attention, attention, unknown: 0, openIssues: attention,
      newestReportAt: "2026-04-20T16:35:00Z",
      apps: [{ name: "PDF Reader", state: attention ? "attention" : "healthy", issue: attention ? "Open update issue" : null },
        { name: "Text Editor", state: "healthy", issue: null }],
    },
  }
}
