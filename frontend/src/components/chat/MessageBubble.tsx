import type { ProductDto } from '../../api/types';
import { DEMO_LABEL, DEMO_NOTE } from '../../chat/demoResponder';
import type { ChatMessage } from '../../chat/types';
import { formatMoney, formatTime } from '../../utils/format';
import { RunResponseCard } from './RunResponseCard';

interface Props {
  message: ChatMessage;
  productsById: Map<number, ProductDto>;
  onSelectProduct: (id: number) => void;
}

export function MessageBubble({ message, productsById, onSelectProduct }: Props) {
  const isUser = message.role === 'user';
  const isDemo = !isUser && message.source === 'offline-demo';
  const matches = (message.matchedProductIds ?? []).map((id) => productsById.get(id)).filter((p): p is ProductDto => Boolean(p));
  return (
    <li className={`message message--${message.role}`}>
      <div className="message__meta">
        <span className="message__author">{isUser ? 'You' : 'Assistant'}</span>
        <time dateTime={message.createdAt.toISOString()}>{formatTime(message.createdAt)}</time>
      </div>
      <div className="message__bubble">
        {isDemo && <p className="message__label">{DEMO_LABEL}</p>}
        {!isUser && message.source === 'agent' && !message.isError && <p className="message__label message__label--agent">Procurement agent</p>}
        {!isUser && message.isError && <p className="message__label message__label--error">Agent unavailable</p>}
        <p className="message__text" role={message.isError ? 'alert' : undefined}>{message.content}</p>
        {message.run && <RunResponseCard run={message.run} />}
        {matches.length > 0 && (
          <ul className="matches" aria-label="Matching catalogue items">
            {matches.map((p) => (
              <li key={p.id}>
                <button type="button" className="match" onClick={() => onSelectProduct(p.id)}>
                  <span className="match__name">{p.name}</span>
                  <span className="match__meta">
                    {p.sku} · {formatMoney(p.unitPriceCents, p.currency)} / {p.unitOfMeasure}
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
