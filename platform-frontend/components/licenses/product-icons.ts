// Original line drawings on a 24-unit grid. Multiple products can serve the same purpose.
export const symbols = {
  office: "M5 8V5q0-2 2-2h10q2 0 2 2v3M3 9h6l2 3h10v7q0 2-2 2H5q-2 0-2-2Z M9 16h6",
  mail: "M4 5h16q2 0 2 2v10q0 2-2 2H4q-2 0-2-2V7q0-2 2-2Z M3 7l9 7 9-7",
  chat: "M5 4h14q2 0 2 2v9q0 2-2 2h-8l-6 4v-4q-2 0-2-2V6q0-2 2-2Z M8 9h8m-8 4h4",
  documents: "M8 3h11q2 0 2 2v12H8Z M4 7v12q0 2 2 2h11 M12 8h5m-5 4h3",
  notes: "M7 3h11q2 0 2 2v10l-6 6H7q-2 0-2-2V5q0-2 2-2Z M14 21v-6h6 M3 8h4m-4 5h4m-4 5h4 M11 8h5",
  storage: "M3 13l3-8h12l3 8v5q0 2-2 2H5q-2 0-2-2Z M3 13h18 M7 16.5h2",
  analysis: "M3 4v14q0 2 2 2h16 M7 15l4-6 4 3 6-8 M16 4h5v5",
  automation: "M3 11V8q0-3 3-3h10l-3-3m3 3-3 3 M21 13v3q0 3-3 3H8l3 3m-3-3 3-3 M9 12a3 3 0 1 0 6 0 3 3 0 1 0-6 0",
  apps: "M4 4h16q2 0 2 2v12q0 2-2 2H4q-2 0-2-2V6q0-2 2-2Z M2 9h20 M10 12l-3 2.5 3 2.5m4-5 3 2.5-3 2.5",
  identity: "M10 6H5q-2 0-2 2v11q0 2 2 2h14q2 0 2-2V8q0-2-2-2h-5 M10 3h4v5h-4Z M10 13a2 2 0 1 0 4 0 2 2 0 1 0-4 0 M8 18q4-5 8 0",
  security: "M7 10V8a5 5 0 0 1 10 0v2 M6 10h12q2 0 2 2v7q0 2-2 2H6q-2 0-2-2v-7q0-2 2-2Z M12 14v3",
  devices: "M12 17H5q-2 0-2-2V5q0-2 2-2h12q2 0 2 2v1 M9 17v4m-3 0h6 M15 9h7v12h-7Z M18 18h1",
  desktop: "M4 4h16q2 0 2 2v9q0 2-2 2H4q-2 0-2-2V6q0-2 2-2Z M12 17v4m-5 0h10 M8 8l3 3-3 3m5-1h3",
  assistant: "M5 7h14q2 0 2 2v8q0 2-2 2h-6l-4 3v-3H5q-2 0-2-2V9q0-2 2-2Z M12 7V3m-2 0h4 M8 12v2m8-2v2",
  business: "M8 8V5q0-2 2-2h4q2 0 2 2v3 M4 8h16q2 0 2 2v8q0 2-2 2H4q-2 0-2-2v-8q0-2 2-2Z M2 12l10 3 10-3 M12 14v3",
  cloud: "M7 18a5 5 0 0 1 0-10 6 6 0 0 1 11 2 4 4 0 0 1 0 8 M10 17l2 2 4-5",
  planning: "M4 4v16 M8 6h7v2H8Z M11 12h10v2H11Z M8 19h6",
  diagrams: "M9 3h6v5H9Z M12 8v5 M5 16v-3h14v3 M2 16h6v5H2Z M16 16h6v5h-6Z",
  video: "M5 4h14q2 0 2 2v12q0 2-2 2H5q-2 0-2-2V6q0-2 2-2Z M10 8l6 4-6 4Z",
  printing: "M7 8V3h10v5 M7 17H3v-7q0-2 2-2h14q2 0 2 2v7h-4 M7 14h10v7H7Z M16 11h1",
  other: "M3 7l9-4 9 4v10l-9 4-9-4Z M3 7l9 4 9-4 M12 11v10",
}

type SymbolName = keyof typeof symbols

// Match specific functions before the suites they are sold with.
const rules: [RegExp, SymbolName][] = [
  [/copilot|agent 365/, "assistant"],
  [/dynamics 365|business central/, "business"],
  [/defender|purview|information protection|insider risk|ediscovery|audit log|data loss prevention/, "security"],
  [/\bentra\b|azure active directory/, "identity"],
  [/intune|cloud pki/, "devices"],
  [/power bi\b|\bfabric\b/, "analysis"],
  [/power automate/, "automation"],
  [/power apps|power pages|power platform/, "apps"],
  [/dataverse|onedrive/, "storage"],
  [/exchange|outlook/, "mail"],
  [/sharepoint|\bword\b/, "documents"],
  [/onenote|\bnotes\b/, "notes"],
  [/\bvisio\b/, "diagrams"],
  [/\bproject\b|planner/, "planning"],
  [/clipchamp|microsoft stream/, "video"],
  [/universal print/, "printing"],
  [/\bteams\b|calling plan|audio conferencing/, "chat"],
  [/azure virtual desktop|windows/, "desktop"],
  [/azure/, "cloud"],
  [/\b(security|compliance)\b/, "security"],
  [/microsoft 365|office 365|\bm365\b|\bviva\b/, "office"],
]

const categories = new Map<string, SymbolName>([
  ["Microsoft 365 & Office", "office"], ["Teams & voice", "chat"], ["Power Platform", "apps"],
  ["Dynamics 365", "business"], ["Security & identity", "security"], ["Copilot & AI", "assistant"],
  ["Windows & devices", "devices"],
])

export function productIcon(title: string, category = ""): SymbolName {
  const name = title.toLowerCase().replaceAll("_", " ").replace(/\b(no|without) (teams|audio conferencing)\b/g, "")
    .replace(/ (with|and microsoft 365) copilot( business)?\b/g, "")
  return rules.find(([pattern]) => pattern.test(name))?.[1] ?? categories.get(category) ?? "other"
}
