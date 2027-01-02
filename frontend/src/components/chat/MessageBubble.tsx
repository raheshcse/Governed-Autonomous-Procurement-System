import { RefreshCw } from 'lucide-react';
import type { ProductDto } from '../../api/types';
import { DEMO_LABEL, DEMO_NOTE } from '../../chat/demoResponder';
import type { ChatMessage } from '../../chat/types';
import { formatMoney, formatTime } from '../../utils/format';
import { RunResponseCard } from './RunResponseCard';

interface Props {
  message: ChatMessage;
  productsById: Map<number, ProductDto>;
  onSelectProduct: (id: number) => void;
  costCentres: string[];
  /** Missing while the agent is working. */
  onRetry?: (clientMessageId: string, text: string) => void;
  /** Sends a new message. Missing while the agent is working. */
  onAsk?: (text: string) => void;
}

export function MessageBubble({ message, productsById, onSelectProduct, costCentres, onRetry, onAsk }: Props) {
  const isUser = message.role === 'user';
  const isDemo = !isUser && message.source === 'offline-demo';
  const matches = (message.matchedProductIds ?? []).map((id) => productsById.get(id)).filter((p): p is ProductDto => Boolean(p));
  const { clientMessageId, retryText } = message;
  return (
    <li className={`message message--${message.role}`}>
      <div className="message__meta">
        <p className="message__author">{isUser ? 'You' : isDemo ? DEMO_LABEL : message.isError ? 'Agent unavailable' : 'Procurement agent'}</p>
        <time dateTime={message.createdAt.toISOString()}>{formatTime(message.createdAt)}</time>
      </div>
      <div className={message.isError ? 'form__error message__bubble--error' : 'message__bubble'}>
        <p className="message__text" role={message.isError ? 'alert' : undefined}>{message.content}</p>
        {message.isError && retryText && clientMessageId && onRetry && (
          <button type="button" className="btn btn--secondary btn--small" onClick={() => onRetry(clientMessageId, retryText)}>
            <RefreshCw size={14} aria-hidden="true" /> Try again
          </button>
        )}
        {message.run && <RunResponseCard run={message.run} costCentreCode={message.costCentreCode ?? null} costCentres={costCentres} onAsk={onAsk} />}
        {matches.length > 0 && (
          <ul className="matches" aria-label="Matching catalogue items">
            {matches.map((p) => (
              <li key={p.id}>
                <button type="button" className="match" onClick={() => onSelectProduct(p.id)}>
                  <span className="match__name">{p.name}</span>
                  <span className="match__meta">
                    <span>{p.sku}</span>
                    <span>
                      {formatMoney(p.unitPriceCents, p.currency)} / {p.unitOfMeasure}
                    </span>
                  </span>
                </button>
              </li>
            ))}
          </ul>
        )}
        {isDemo && <p className="message__note">{DEMO_NOTE}</p>}
      </div>
    </li>
  );
}
