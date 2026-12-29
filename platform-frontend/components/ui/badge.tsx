import * as React from "react"
import { cn } from "@/lib/utils"

type BadgeVariant = "default" | "secondary" | "outline" | "success" | "pending" | "info" | "destructive" | "neutral"

const variantClasses: Record<BadgeVariant, string> = {
  default: "ui-badge ui-badge-default",
  secondary: "ui-badge ui-badge-secondary",
  outline: "ui-badge ui-badge-outline",
  success: "ui-badge ui-badge-success",
  pending: "ui-badge ui-badge-pending",
  info: "ui-badge ui-badge-info",
  destructive: "ui-badge ui-badge-destructive",
  neutral: "ui-badge ui-badge-neutral",
}

export function Badge({ className, variant = "default", ...props }: React.HTMLAttributes<HTMLSpanElement> & { variant?: BadgeVariant }) {
  return <span className={cn(variantClasses[variant], className)} {...props} />
}
