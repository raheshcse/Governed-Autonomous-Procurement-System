import type { ProcurementRunResponse } from '../api/types';

export type ChatRole = 'user' | 'assistant';

/** Who produced an assistant message. The offline demo is never presented as the agent. */
export type ChatSource = 'agent' | 'offline-demo';

export type ChatMode = 'agent' | 'offline';

export interface ChatMessage {
  id: string;
  role: ChatRole;
  content: string;
  createdAt: Date;
  /** Assistant messages only. */
  source?: ChatSource;
  /** Assistant messages only: the agent could not answer; content is the (safe) error text. */
  isError?: boolean;
  /** User messages, and error messages about one: the id under which the server knows the message. Sending it again under this id never asks twice. */
  clientMessageId?: string;
  /** Error messages only: the text that can be sent again. */
  retryText?: string;
  /** Agent messages only: the full structured run result. */
  run?: ProcurementRunResponse;
  /** The cost centre that run was made for. */
  costCentreCode?: string | null;
  /** Offline-demo messages only: product ids from the catalogue that matched the request words. */
  matchedProductIds?: number[];
}
