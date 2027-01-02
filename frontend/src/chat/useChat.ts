import { useCallback, useEffect, useRef, useState } from 'react';
import { clearConversationHistory, createConversation, deleteConversation, getConversation, listConversations, saveOfflineTurn, type ConversationMessage, type ConversationSummary } from '../api/conversations';
import { ApiError } from '../api/client';
import { createRun } from '../api/procurement';
import type { ProductDto } from '../api/types';
import type { Industry } from '../config/industries';
import { buildDemoReply } from './demoResponder';
import type { ChatMessage, ChatMode } from './types';

/** A short pause so the pending state is visible in offline mode; that lookup is a local search. */
const REPLY_DELAY_MS = 450;

function newId() {
  return typeof crypto !== 'undefined' && 'randomUUID' in crypto ? crypto.randomUUID() : `turn-${Date.now()}-${Math.random().toString(36).slice(2)}`;
}

const isNotFound = (error: unknown) => error instanceof ApiError && error.status === 404;

/** Deletes a conversation. One that the server confirms is already gone (deleted in another tab, for example) counts as deleted; every other failure is thrown. */
async function deleteOrConfirmGone(id: string) {
  try {
    await deleteConversation(id);
  } catch (error) {
    if (!isNotFound(error)) throw error;
    const stillThere = await getConversation(id, 1).then(() => true, (check: unknown) => !isNotFound(check));
    if (stillThere) throw error;
  }
}

function asMessage(message: ConversationMessage): ChatMessage {
  return {
    id: String(message.id),
    role: message.role === 'User' ? 'user' : 'assistant',
    content: message.content,
    createdAt: new Date(message.createdAtUtc),
    source: message.source ?? undefined,
    run: message.run ?? undefined,
    costCentreCode: message.costCentreCode,
    matchedProductIds: message.matchedProductIds ?? undefined,
    clientMessageId: message.clientMessageId ?? undefined,
  };
}

/**
 * Server history is authoritative. A conversation ID is created for each new context and is never inferred from
 * messages left in the browser, so a new chat cannot continue a prior clarification request.
 */
export function useChat(
  industry: Industry,
  industryProducts: ProductDto[] | null,
  costCentreCode = '',
  onIndustryChange?: (industryCode: string) => void,
) {
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [pending, setPending] = useState(false);
  const [mode, setModeState] = useState<ChatMode>('agent');
  const [conversations, setConversations] = useState<ConversationSummary[]>([]);
  const [activeConversation, setActiveConversation] = useState<ConversationSummary | null>(null);
  const [historyLoading, setHistoryLoading] = useState(true);
  const [loadingConversationId, setLoadingConversationId] = useState<string | null>(null);
  const [loadingOlderMessages, setLoadingOlderMessages] = useState(false);
  const [historyHasMore, setHistoryHasMore] = useState(false);
  const [messageCursor, setMessageCursor] = useState<number | null>(null);
  const [conversationHasMore, setConversationHasMore] = useState(false);
  const [conversationSkip, setConversationSkip] = useState(0);
  const [historyError, setHistoryError] = useState<string | null>(null);
  const timer = useRef<number | undefined>(undefined);
  const abort = useRef<AbortController | null>(null);
  const activeRef = useRef<ConversationSummary | null>(null);
  const previousIndustry = useRef(industry.code);

  const stopWork = useCallback(() => {
    window.clearTimeout(timer.current);
    abort.current?.abort();
    abort.current = null;
  }, []);

  useEffect(() => stopWork, [stopWork]);

  const activate = useCallback((conversation: ConversationSummary | null) => {
    activeRef.current = conversation;
    setActiveConversation(conversation);
  }, []);

  const refreshConversations = useCallback(async () => {
    try {
      const page = await listConversations();
      setConversations(page.conversations);
      setConversationHasMore(page.hasMore);
      setConversationSkip(page.nextSkip);
      setHistoryError(null);
      if (activeRef.current) {
        const updated = page.conversations.find((c) => c.id === activeRef.current?.id);
        if (updated) activate(updated);
      }
    } catch (error) {
      setHistoryError(error instanceof Error ? error.message : 'Conversation history could not be loaded.');
    }
  }, [activate]);

  useEffect(() => {
    const controller = new AbortController();
    listConversations(50, 0, controller.signal)
      .then((page) => {
        setConversations(page.conversations);
        setConversationHasMore(page.hasMore);
        setConversationSkip(page.nextSkip);
      })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setHistoryError(error instanceof Error ? error.message : 'Conversation history could not be loaded.');
      })
      .finally(() => {
        if (!controller.signal.aborted) setHistoryLoading(false);
      });
    return () => controller.abort();
  }, []);

  useEffect(() => {
    if (previousIndustry.current === industry.code) return;
    previousIndustry.current = industry.code;
    if (activeRef.current?.industryCode && activeRef.current.industryCode !== industry.code) {
      stopWork();
      setPending(false);
      activate(null);
      setMessages([]);
      setHistoryHasMore(false);
      setMessageCursor(null);
    }
  }, [activate, industry.code, stopWork]);

  const setMode = useCallback(
    (next: ChatMode) => {
      stopWork();
      setPending(false);
      setModeState(next);
    },
    [stopWork],
  );

  const startNewChat = useCallback(async () => {
    stopWork();
    setPending(false);
    setHistoryError(null);
    try {
      const conversation = await createConversation(industry.code);
      setConversations((existing) => [conversation, ...existing.filter((c) => c.id !== conversation.id)]);
      activate(conversation);
      setMessages([]);
      setHistoryHasMore(false);
      setMessageCursor(null);
      return true;
    } catch (error) {
      setHistoryError(error instanceof Error ? error.message : 'A new conversation could not be created.');
      return false;
    }
  }, [activate, industry.code, stopWork]);

  const openConversation = useCallback(
    async (id: string) => {
      stopWork();
      setPending(false);
      activate(null);
      setMessages([]);
      setHistoryHasMore(false);
      setMessageCursor(null);
      setLoadingConversationId(id);
      setHistoryError(null);
      try {
        const page = await getConversation(id);
        activate(page.conversation);
        setMessages(page.messages.map(asMessage));
        setHistoryHasMore(page.hasMore);
        setMessageCursor(page.nextBeforeMessageId);
        if (page.conversation.industryCode) onIndustryChange?.(page.conversation.industryCode);
      } catch (error) {
        setHistoryError(error instanceof Error ? error.message : 'The conversation could not be opened.');
      } finally {
        setLoadingConversationId(null);
      }
    },
    [activate, onIndustryChange, stopWork],
  );

  const loadOlderMessages = useCallback(async () => {
    const active = activeRef.current;
    if (!active || messageCursor === null || loadingOlderMessages) return;
    setLoadingOlderMessages(true);
    try {
      const page = await getConversation(active.id, 100, messageCursor);
      setMessages((current) => [...page.messages.map(asMessage), ...current]);
      setHistoryHasMore(page.hasMore);
      setMessageCursor(page.nextBeforeMessageId);
    } catch (error) {
      setHistoryError(error instanceof Error ? error.message : 'Older messages could not be loaded.');
    } finally {
      setLoadingOlderMessages(false);
    }
  }, [loadingOlderMessages, messageCursor]);

  const loadOlderConversations = useCallback(async () => {
    if (!conversationHasMore || historyLoading) return;
    setHistoryLoading(true);
    try {
      const page = await listConversations(50, conversationSkip);
      setConversations((current) => [...current, ...page.conversations.filter((c) => !current.some((item) => item.id === c.id))]);
      setConversationHasMore(page.hasMore);
      setConversationSkip(page.nextSkip);
    } catch (error) {
      setHistoryError(error instanceof Error ? error.message : 'Older conversations could not be loaded.');
    } finally {
      setHistoryLoading(false);
    }
  }, [conversationHasMore, conversationSkip, historyLoading]);

  const clearHistory = useCallback(async () => {
    stopWork();
    setPending(false);
    setHistoryError(null);
    try {
      await clearConversationHistory();
      activate(null);
      setMessages([]);
      setConversations([]);
      setConversationHasMore(false);
      setConversationSkip(0);
      setHistoryHasMore(false);
      setMessageCursor(null);
      await refreshConversations();
    } catch (error) {
      setHistoryError(error instanceof Error ? error.message : 'Conversation history could not be cleared.');
      throw error;
    }
  }, [activate, refreshConversations, stopWork]);

  const removeConversation = useCallback(async (conversationId: string) => {
    const isActive = activeRef.current?.id === conversationId;
    if (isActive) {
      stopWork();
      setPending(false);
    }
    setHistoryError(null);
    try {
      await deleteOrConfirmGone(conversationId);
      if (isActive) {
        activate(null);
        setMessages([]);
        setHistoryHasMore(false);
        setMessageCursor(null);
      }
      setConversations((current) => current.filter((conversation) => conversation.id !== conversationId));
      await refreshConversations();
    } catch (error) {
      setHistoryError(error instanceof Error ? error.message : 'The conversation could not be deleted.');
      throw error;
    }
  }, [activate, refreshConversations, stopWork]);

  const askAgent = useCallback(
    async (conversationId: string, clientMessageId: string, message: string) => {
      const controller = new AbortController();
      abort.current = controller;
      try {
        const run = await createRun({ message, industryCode: industry.code, conversationId, clientMessageId, costCentreCode: costCentreCode || undefined }, controller.signal);
        setMessages((current) =>
          current.some((m) => m.id === run.runId)
            ? current
            : [...current, { id: run.runId, role: 'assistant', source: 'agent', content: run.message, createdAt: new Date(), run, costCentreCode: costCentreCode || null }],
        );
        void refreshConversations();
      } catch (error) {
        if (controller.signal.aborted) return;
        const unreached = !(error instanceof ApiError) || error.status === null; // no answer at all: the server's own words are not there
        const content = unreached ? 'The procurement assistant could not be reached. Your request has not been submitted. Please try again shortly.' : error.message;
        const refused = error instanceof ApiError && error.status === 400; // the same text would be refused again
        setMessages((current) => [
          ...current,
          { id: newId(), role: 'assistant', source: 'agent', isError: true, content, createdAt: new Date(), clientMessageId, retryText: refused ? undefined : message },
        ]);
      } finally {
        if (abort.current === controller) {
          abort.current = null;
          setPending(false);
        }
      }
    },
    [costCentreCode, industry.code, refreshConversations],
  );

  const send = useCallback(
    async (text: string) => {
      const trimmed = text.trim();
      if (!trimmed || pending) return;
      setHistoryError(null);
      setPending(true);

      let conversation = activeRef.current;
      if (!conversation) {
        try {
          conversation = await createConversation(industry.code);
          setConversations((existing) => [conversation!, ...existing.filter((c) => c.id !== conversation!.id)]);
          activate(conversation);
        } catch (error) {
          setHistoryError(error instanceof Error ? error.message : 'A new conversation could not be created.');
          setPending(false);
          return;
        }
      }

      const clientMessageId = newId();
      setMessages((current) => [...current, { id: clientMessageId, role: 'user', content: trimmed, createdAt: new Date(), clientMessageId }]);

      if (mode === 'offline') {
        timer.current = window.setTimeout(() => {
          const reply = buildDemoReply(trimmed, industry, industryProducts);
          const assistantMessage: ChatMessage = {
            id: newId(),
            role: 'assistant',
            source: 'offline-demo',
            content: reply.content,
            createdAt: new Date(),
            matchedProductIds: reply.matchedProductIds,
          };
          setMessages((current) => [...current, assistantMessage]);
          void saveOfflineTurn(conversation!.id, {
            clientMessageId,
            userMessage: trimmed,
            assistantMessage: reply.content,
            matchedProductIds: reply.matchedProductIds,
          })
            .then(refreshConversations)
            .catch((error: unknown) => setHistoryError(error instanceof Error ? error.message : 'The offline conversation could not be saved.'));
          setPending(false);
        }, REPLY_DELAY_MS);
        return;
      }

      await askAgent(conversation.id, clientMessageId, trimmed);
    },
    [activate, askAgent, industry, industryProducts, mode, pending, refreshConversations],
  );

  /** Sends a message that got no answer again, under the same id. If the server answered it after all, that answer comes back and no second one is made. */
  const retry = useCallback(
    async (clientMessageId: string, text: string) => {
      const conversation = activeRef.current;
      if (!conversation || pending) return;
      setHistoryError(null);
      setPending(true);
      setMessages((current) => current.filter((message) => !(message.isError && message.clientMessageId === clientMessageId)));
      await askAgent(conversation.id, clientMessageId, text);
    },
    [askAgent, pending],
  );

  /** Stops waiting for the agent. The message stays and can be sent again. */
  const stop = useCallback(() => {
    stopWork();
    setPending(false);
  }, [stopWork]);

  return {
    messages,
    pending,
    mode,
    setMode,
    send,
    retry,
    stop,
    conversations,
    activeConversation,
    historyLoading,
    loadingConversationId,
    loadingOlderMessages,
    historyHasMore,
    conversationHasMore,
    historyError,
    startNewChat,
    openConversation,
    loadOlderMessages,
    loadOlderConversations,
    clearHistory,
    removeConversation,
  };
}
