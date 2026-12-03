import { Info, RefreshCw, TriangleAlert } from 'lucide-react';
import type { ReactNode } from 'react';

interface Props {
  kind: 'loading' | 'error' | 'empty' | 'info';
  title: string;
  children?: ReactNode;
  onRetry?: () => void;
}

/** One component for loading, error, empty and informational states, so they look and read consistently. */
export function StateMessage({ kind, title, children, onRetry }: Props) {
  return (
    <div className={`state state--${kind}`} role={kind === 'error' ? 'alert' : 'status'}>
      <span className="state__icon" aria-hidden="true">
        {kind === 'loading' ? <span className="spinner" /> : kind === 'error' ? <TriangleAlert size={20} /> : <Info size={20} />}
      </span>
      <div>
        <p className="state__title">{title}</p>
        {children && <p className="state__text">{children}</p>}
        {onRetry && (
          <button type="button" className="btn btn--secondary btn--small" onClick={onRetry}>
            <RefreshCw size={14} aria-hidden="true" /> Try again
          </button>
        )}
      </div>
    </div>
  );
}
