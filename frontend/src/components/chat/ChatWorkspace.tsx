import { Trash2 } from 'lucide-react';
import { useEffect, useMemo, useRef, useState } from 'react';
import type { ProductDto } from '../../api/types';
import { useChat } from '../../chat/useChat';
import type { Industry } from '../../config/industries';
import { ChatInput } from './ChatInput';
import { MessageBubble } from './MessageBubble';
import { WelcomeState } from './WelcomeState';

interface Props {
  industry: Industry;
  /** Products of the selected industry, or null while the catalogue is not available. */
  industryProducts: ProductDto[] | null;
  /** Every catalogue product, so matches in earlier messages still resolve after the industry changes. */
  lookupProducts: ProductDto[];
  onSelectProduct: (id: number) => void;
}

export function ChatWorkspace({ industry, industryProducts, lookupProducts, onSelectProduct }: Props) {
  const { messages, pending, mode, setMode, send, clear } = useChat(industry, industryProducts);
  const [confirmingClear, setConfirmingClear] = useState(false);
  const endRef = useRef<HTMLDivElement>(null);
  const productsById = useMemo(() => new Map(lookupProducts.map((p) => [p.id, p])), [lookupProducts]);

  useEffect(() => {
    endRef.current?.scrollIntoView({ block: 'end' });
  }, [messages, pending]);

  return (
    <section className="chat" aria-label="Chat workspace">
      <header className="chat__header">
        <div>
          <h2 className="chat__title">Assistant</h2>
          <p className="chat__sub">
            {mode === 'agent' ? 'Procurement agent' : 'Offline demo (no agent)'} · {industry.displayName}
          </p>
        </div>
        <label className="toggle">
          <input type="checkbox" checked={mode === 'offline'} onChange={(e) => setMode(e.target.checked ? 'offline' : 'agent')} />
          Offline demo mode (no AI agent)
        </label>
        {messages.length > 0 && !confirmingClear && (
          <button type="button" className="btn btn--ghost" onClick={() => setConfirmingClear(true)}>
            <Trash2 size={16} aria-hidden="true" /> Clear conversation
          </button>
        )}
        {confirmingClear && (
          <div className="confirm" role="alertdialog" aria-label="Confirm clearing the conversation">
            <span>Clear all messages?</span>
            <button
              type="button"
              className="btn btn--danger btn--small"
              onClick={() => {
                clear();
                setConfirmingClear(false);
              }}
            >
              Clear
            </button>
            <button type="button" className="btn btn--secondary btn--small" onClick={() => setConfirmingClear(false)}>
              Cancel
            </button>
          </div>
        )}
      </header>

      <div className="chat__body">
        {messages.length === 0 ? (
          <WelcomeState industry={industry} mode={mode} onSuggest={send} />
        ) : (
          <ol className="messages" aria-label="Conversation" aria-live="polite">
            {messages.map((m) => (
              <MessageBubble key={m.id} message={m} productsById={productsById} onSelectProduct={onSelectProduct} />
            ))}
            {pending && (
              <li className="message message--assistant" role="status">
                <div className="message__bubble message__bubble--pending">
                  <span className="spinner" aria-hidden="true" />{' '}
                  {mode === 'agent' ? 'The procurement agent is working…' : 'Searching the loaded catalogue…'}
                </div>
              </li>
            )}
          </ol>
        )}
        <div ref={endRef} />
      </div>

      <ChatInput disabled={pending} onSend={send} />
    </section>
  );
}
