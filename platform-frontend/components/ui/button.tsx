import * as React from "react"
import { cn } from "@/lib/utils"

type ButtonVariant = "default" | "outline" | "ghost" | "destructive"
type ButtonSize = "default" | "sm" | "lg"

export interface ButtonProps extends React.ButtonHTMLAttributes<HTMLButtonElement> {
  variant?: ButtonVariant
  size?: ButtonSize
}

const variantClasses: Record<ButtonVariant, string> = {
  default: "ui-button ui-button-default",
  outline: "ui-button ui-button-outline",
  ghost: "ui-button ui-button-ghost",
  destructive: "ui-button ui-button-destructive",
}

const sizeClasses: Record<ButtonSize, string> = {
  default: "ui-button-size-default",
  sm: "ui-button-size-sm",
  lg: "ui-button-size-lg",
}

export function Button({ className, variant = "default", size = "default", ...props }: ButtonProps) {
  return <button className={cn(variantClasses[variant], sizeClasses[size], className)} {...props} />
}
