import { PanelLeft, Plus, RefreshCw, Square, Trash2, X } from 'lucide-react';
import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import type { ConversationSummary } from '../../api/conversations';
import type { ProductDto } from '../../api/types';
import { useChat } from '../../chat/useChat';
import type { Industry } from '../../config/industries';
import { ConfirmDialog } from '../common/Modal';
import { ChatInput } from './ChatInput';
import { MessageBubble } from './MessageBubble';
import { WelcomeState } from './WelcomeState';

interface Props {
  industry: Industry;
  /** The industry choice, shown in the header. */
  industrySelector?: ReactNode;
  industryProducts: ProductDto[] | null;
  lookupProducts: ProductDto[];
  onSelectProduct: (id: number) => void;
  costCentres: string[];
  /** The person may charge to every cost centre of a department, so there is no list to choose from. */
  wholeDepartment?: boolean;
  onIndustryChange: (industryCode: string) => void;
}

function updatedLabel(value: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? 'Updated date unavailable' : `Updated ${new Intl.DateTimeFormat('en-NZ', { dateStyle: 'medium', timeStyle: 'short' }).format(date)}`;
}

export function ChatWorkspace({ industry, industrySelector, industryProducts, lookupProducts, onSelectProduct, costCentres, wholeDepartment = false, onIndustryChange }: Props) {
  const [costCentre, setCostCentre] = useState(costCentres.length === 1 ? costCentres[0] : '');
  const chat = useChat(industry, industryProducts, costCentre, onIndustryChange);
  const { messages, pending, mode, conversations, activeConversation, historyLoading, loadingConversationId, historyError } = chat;
  const [confirmingClear, setConfirmingClear] = useState(false);
  const [toDelete, setToDelete] = useState<ConversationSummary | null>(null);
  // On a small screen the saved chats lie over the open chat until they are closed.
  const [historyOpen, setHistoryOpen] = useState(false);
  const endRef = useRef<HTMLDivElement>(null);
  const productsById = useMemo(() => new Map(lookupProducts.map((p) => [p.id, p])), [lookupProducts]);
  const last = messages[messages.length - 1];

  useEffect(() => {
    endRef.current?.scrollIntoView({ block: 'end' });
  }, [messages, pending]);

  return (
    <section className="chat" aria-label="Chat workspace">
      <aside className={`chat__history${historyOpen ? ' chat__history--open' : ''}`} aria-label="Conversation history">
        <div className="chat__history-header">
          <h2 className="chat__history-title">Your chats</h2>
          <div className="actions">
            <button
              type="button"
              className="btn btn--primary btn--small"
              onClick={() => {
                setHistoryOpen(false);
                void chat.startNewChat();
              }}
            >
              <Plus size={16} aria-hidden="true" /> New Chat
            </button>
            <button type="button" className="icon-btn chat__history-close" onClick={() => setHistoryOpen(false)} aria-label="Close your chats">
              <X size={18} aria-hidden="true" />
            </button>
          </div>
        </div>
        {/* While a dialog is open, it shows its own error. */}
        {historyError && !toDelete && !confirmingClear && <p className="form__error" role="alert">{historyError}</p>}
        {historyLoading && conversations.length === 0 ? (
          <p className="chat__history-state" role="status">Loading conversations…</p>
        ) : conversations.length === 0 ? (
          <p className="chat__history-state">No saved conversations. Send a message to start one.</p>
        ) : (
          <ol className="chat__history-list" aria-label="Previous conversations">
            {conversations.map((conversation) => {
              const active = activeConversation?.id === conversation.id;
              return (
                <li key={conversation.id} className={`chat__history-row${active ? ' chat__history-row--active' : ''}`}>
                  <button
                    type="button"
                    className="chat__history-item"
                    aria-current={active ? 'true' : undefined}
                    title={conversation.title}
                    disabled={loadingConversationId !== null}
                    onClick={() => {
                      setHistoryOpen(false);
                      void chat.openConversation(conversation.id);
                    }}
                  >
                    <span className="chat__history-item-title">{conversation.title}</span>
                    <span className="chat__history-item-date">{updatedLabel(conversation.lastUpdatedAtUtc)}</span>
                  </button>
                  <button
                    type="button"
                    className="icon-btn chat__history-delete"
                    aria-label="Delete chat"
                    title={`Delete “${conversation.title}”`}
                    disabled={loadingConversationId !== null}
                    onClick={() => setToDelete(conversation)}
                  >
                    <Trash2 size={16} aria-hidden="true" />
                  </button>
                </li>
              );
            })}
          </ol>
        )}
        {chat.conversationHasMore && !historyLoading && (
          <button type="button" className="btn btn--ghost btn--small" onClick={() => void chat.loadOlderConversations()}>
            Load older conversations
          </button>
        )}
        <button type="button" className="btn btn--danger-quiet btn--small" onClick={() => setConfirmingClear(true)}>
          <Trash2 size={14} aria-hidden="true" /> Clear Chat History
        </button>
      </aside>

      <div className="chat__main">
        <header className="chat__header">
          <button type="button" className="btn btn--secondary btn--small chat__history-open" aria-expanded={historyOpen} onClick={() => setHistoryOpen(true)}>
            <PanelLeft size={16} aria-hidden="true" /> Your chats
          </button>
          <h1 className="chat__title">Assistant</h1>
          {industrySelector}
          {wholeDepartment && (
            <label className="toggle">
              Cost centre
              <input className="input" value={costCentre} maxLength={40} onChange={(e) => setCostCentre(e.target.value)} placeholder="For example MFG-001" />
            </label>
          )}
          {!wholeDepartment && costCentres.length > 1 && (
            <label className="toggle">
              Cost centre
              <select className="input" value={costCentre} onChange={(e) => setCostCentre(e.target.value)}>
                <option value="">None chosen</option>
                {costCentres.map((code) => <option key={code} value={code}>{code}</option>)}
              </select>
            </label>
          )}
          <label className="toggle">
            <input type="checkbox" checked={mode === 'offline'} onChange={(e) => chat.setMode(e.target.checked ? 'offline' : 'agent')} />
            Offline demo mode (no AI agent)
          </label>
        </header>

        <div className="chat__body">
          {loadingConversationId ? (
            <p className="chat__history-state" role="status">Loading conversation…</p>
          ) : messages.length === 0 ? (
            <WelcomeState industry={industry} mode={mode} onSuggest={chat.send} />
          ) : (
            <>
              {chat.historyHasMore && (
                <button type="button" className="btn btn--ghost btn--small" disabled={chat.loadingOlderMessages} onClick={() => void chat.loadOlderMessages()}>
                  {chat.loadingOlderMessages ? 'Loading older messages…' : 'Load earlier messages'}
                </button>
              )}
              <ol className="messages" aria-label="Conversation" aria-live="polite">
                {messages.map((message) => (
                  <MessageBubble
                    key={message.id}
                    costCentres={costCentres}
                    message={message}
                    productsById={productsById}
                    onSelectProduct={onSelectProduct}
                    onRetry={pending ? undefined : chat.retry}
                    onAsk={pending || mode !== 'agent' ? undefined : (text) => void chat.send(text)}
                  />
                ))}
                {!pending && last.role === 'user' && (
                  <li className="message message--assistant">
                    <div className="notice notice--warn message__bubble--error" role="status">
                      <p>This message was not answered: the request was interrupted. Nothing was recommended or ordered.</p>
                      {last.clientMessageId && mode === 'agent' ? (
                        <button type="button" className="btn btn--secondary btn--small" onClick={() => void chat.retry(last.clientMessageId!, last.content)}>
                          <RefreshCw size={14} aria-hidden="true" /> Send it again
                        </button>
                      ) : (
                        <p>Send it again to continue.</p>
                      )}
                    </div>
                  </li>
                )}
                {pending && (
                  <li className="message message--assistant" role="status">
                    <div className="message__bubble message__bubble--pending">
                      <span className="spinner" aria-hidden="true" />
                      <span>{mode === 'agent' ? 'The procurement agent is working…' : 'Searching the loaded catalogue…'}</span>
                      {mode === 'agent' && (
                        <button type="button" className="btn btn--ghost btn--small" onClick={chat.stop}>
                          <Square size={12} aria-hidden="true" /> Stop
                        </button>
                      )}
                    </div>
                  </li>
                )}
              </ol>
            </>
          )}
          <div ref={endRef} />
        </div>
        <ChatInput mode={mode} disabled={pending || loadingConversationId !== null || historyLoading} onSend={chat.send} />
      </div>

      {confirmingClear && (
        <ConfirmDialog
          title="Clear all chat history?"
          label="Confirm clearing conversation history"
          confirm="Delete all history"
          danger
          onClose={() => setConfirmingClear(false)}
          onConfirm={chat.clearHistory}
        >
          <p>Permanently delete all conversations and messages saved to your account? Your orders, their approvals and their official records will not change.</p>
        </ConfirmDialog>
      )}
      {toDelete && (
        <ConfirmDialog title="Delete this chat?" label="Confirm deleting chat" confirm="Delete chat" danger onClose={() => setToDelete(null)} onConfirm={() => chat.removeConversation(toDelete.id)}>
          <p>
            Permanently delete <strong>“{toDelete.title}”</strong> and its messages?
          </p>
          <p>Other conversations, your orders, their approvals and their official records will not change.</p>
        </ConfirmDialog>
      )}
    </section>
  );
}
