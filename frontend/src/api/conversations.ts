import { command, query } from './client';
import type { ProcurementRunResponse } from './types';

export interface ConversationSummary {
  id: string;
  title: string;
  industryCode: string | null;
  createdAtUtc: string;
  lastUpdatedAtUtc: string;
  messageCount: number;
}

export interface ConversationListPage {
  conversations: ConversationSummary[];
  hasMore: boolean;
  nextSkip: number;
}

export interface ConversationMessage {
  id: number;
  role: 'User' | 'Assistant';
  content: string;
  createdAtUtc: string;
  source: 'agent' | 'offline-demo' | null;
  run: ProcurementRunResponse | null;
  costCentreCode: string | null;
  matchedProductIds: number[] | null;
  clientMessageId?: string | null;
}

export interface ConversationHistoryPage {
  conversation: ConversationSummary;
  messages: ConversationMessage[];
  hasMore: boolean;
  nextBeforeMessageId: number | null;
}

export function listConversations(take = 50, skip = 0, signal?: AbortSignal): Promise<ConversationListPage> {
  return query<ConversationListPage>(`/api/assistant/conversations?take=${take}&skip=${skip}`, signal);
}

export function createConversation(industryCode: string): Promise<ConversationSummary> {
  return command<ConversationSummary>('/api/assistant/conversations', { industryCode });
}

export function getConversation(id: string, take = 100, beforeMessageId?: number, signal?: AbortSignal): Promise<ConversationHistoryPage> {
  const queryString = new URLSearchParams({ take: String(take) });
  if (beforeMessageId !== undefined) queryString.set('beforeMessageId', String(beforeMessageId));
  return query<ConversationHistoryPage>(`/api/assistant/conversations/${encodeURIComponent(id)}?${queryString}`, signal);
}

export function saveOfflineTurn(
  conversationId: string,
  turn: { clientMessageId: string; userMessage: string; assistantMessage: string; matchedProductIds: number[] },
): Promise<void> {
  return command<void>(`/api/assistant/conversations/${encodeURIComponent(conversationId)}/offline-turns`, turn);
}

export function clearConversationHistory(): Promise<void> {
  return command<void>('/api/assistant/conversations', {}, 'DELETE');
}

export function deleteConversation(id: string): Promise<void> {
  return command<void>(`/api/assistant/conversations/${encodeURIComponent(id)}`, {}, 'DELETE');
}
