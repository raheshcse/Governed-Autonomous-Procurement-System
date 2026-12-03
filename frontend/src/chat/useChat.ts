import { useCallback, useEffect, useRef, useState } from 'react';
import { createRun } from '../api/procurement';
import type { ProductDto } from '../api/types';
import type { Industry } from '../config/industries';
import { buildDemoReply } from './demoResponder';
import type { ChatMessage, ChatMode } from './types';

/** A short pause so the pending state is visible in offline mode; that lookup is a local search. */
const REPLY_DELAY_MS = 450;

let nextId = 1;
const newId = () => `m${nextId++}`;

/**
 * Conversation state lives in memory for this browser session only.
 * Default mode "agent" calls the backend procurement agent. Mode "offline" is an explicit, labelled local catalogue
 * search that never calls the agent. The two are never mixed up and a failed agent call never falls back silently.
 */
export function useChat(industry: Industry, industryProducts: ProductDto[] | null) {
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [pending, setPending] = useState(false);
  const [mode, setModeState] = useState<ChatMode>('agent');
  const timer = useRef<number | undefined>(undefined);
  const abort = useRef<AbortController | null>(null);
  const conversationId = useRef<string | undefined>(undefined);

  const stopWork = useCallback(() => {
    window.clearTimeout(timer.current);
    abort.current?.abort();
    abort.current = null;
  }, []);

  useEffect(() => stopWork, [stopWork]);

  // A clarification conversation belongs to one industry: start fresh when the industry changes.
  useEffect(() => {
    conversationId.current = undefined;
  }, [industry.code]);

  const setMode = useCallback(
    (next: ChatMode) => {
      stopWork();
      setPending(false);
      setModeState(next);
    },
    [stopWork],
  );

  const send = useCallback(
    async (text: string) => {
      const trimmed = text.trim();
      if (!trimmed || pending) return;
      setMessages((m) => [...m, { id: newId(), role: 'user', content: trimmed, createdAt: new Date() }]);
      setPending(true);

      if (mode === 'offline') {
        timer.current = window.setTimeout(() => {
          const reply = buildDemoReply(trimmed, industry, industryProducts);
          setMessages((m) => [
            ...m,
            { id: newId(), role: 'assistant', source: 'offline-demo', content: reply.content, createdAt: new Date(), matchedProductIds: reply.matchedProductIds },
          ]);
          setPending(false);
        }, REPLY_DELAY_MS);
        return;
      }

      const controller = new AbortController();
      abort.current = controller;
      try {
        const run = await createRun({ message: trimmed, industryCode: industry.code, conversationId: conversationId.current }, controller.signal);
        conversationId.current = run.conversationId;
        setMessages((m) => [...m, { id: newId(), role: 'assistant', source: 'agent', content: run.message, createdAt: new Date(), run }]);
      } catch (error) {
        if (controller.signal.aborted) return;
        const content = error instanceof Error ? error.message : 'The procurement agent could not be reached.';
        setMessages((m) => [...m, { id: newId(), role: 'assistant', source: 'agent', isError: true, content, createdAt: new Date() }]);
      } finally {
        if (abort.current === controller) {
          abort.current = null;
          setPending(false);
        }
      }
    },
    [industry, industryProducts, mode, pending],
  );

  const clear = useCallback(() => {
    stopWork();
    conversationId.current = undefined;
    setPending(false);
    setMessages([]);
  }, [stopWork]);

  return { messages, pending, mode, setMode, send, clear };
}
