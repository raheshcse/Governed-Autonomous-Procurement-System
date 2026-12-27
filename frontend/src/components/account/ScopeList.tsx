import type { Scope } from '../../auth/types';
import { formatMoney } from '../../utils/format';

export function ScopeList({ scopes, onRemove }: { scopes: Scope[]; onRemove?: (scope: Scope) => void }) {
  if (scopes.length === 0) return <p className="muted">No department or cost centre is assigned yet.</p>;
  return (
    <ul className="scopes">
      {scopes.map((s) => {
        const text = `${s.department === '*' ? 'All departments' : s.department}, ${s.costCentreCode === '*' ? 'all cost centres' : s.costCentreCode}${s.maxTransactionCents === null ? '' : `, up to ${formatMoney(s.maxTransactionCents, 'NZD')}`}`;
        return (
          <li key={`${s.department}|${s.costCentreCode}`}>
            {text}
            {onRemove && (
              <button type="button" className="link" onClick={() => onRemove(s)} aria-label={`Remove ${text}`}>
                Remove
              </button>
            )}
          </li>
        );
      })}
    </ul>
  );
}
