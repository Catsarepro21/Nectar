export type TransferDirection = "send" | "receive";

export type TransferStatus =
  | "pending_confirmation"
  | "connecting"
  | "transferring"
  | "completed"
  | "cancelled"
  | "rejected"
  | "failed";
