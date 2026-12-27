import { Boxes, MessageSquare, ScrollText, UserRound, Users } from 'lucide-react';
import { VIEW_NAMES, type View } from '../../auth/views';
import { PRODUCT_NAME } from '../../config/app';

const PLANNED = ['Approvals', 'Orders', 'Audit trail'];

export function BrandMark() {
  return (
    <svg viewBox="0 0 32 32" width="30" height="30" aria-hidden="true" focusable="false">
      <rect width="32" height="32" rx="7" fill="#2b4fb8" />
      <path d="M9 11h14l-1.6 9H10.6z M12 11V9.5a4 4 0 0 1 8 0V11" fill="none" stroke="#fff" strokeWidth="2" strokeLinejoin="round" strokeLinecap="round" />
    </svg>
  );
}

const ICONS = { chat: MessageSquare, catalogue: Boxes, accounts: Users, events: ScrollText, account: UserRound };

interface Props {
  /** The pages of the signed-in role, in order. */
  views: View[];
  /** Null when the address names a page this role does not have. */
  view: View | null;
  onViewChange: (view: View) => void;
}

/** Desktop navigation. On smaller screens the same view switch appears as tabs (see ViewTabs). */
export function Sidebar({ views, view, onViewChange }: Props) {
  return (
    <aside className="sidebar" aria-label="Application">
      <div className="sidebar__brand">
        <BrandMark />
        <span className="sidebar__name">{PRODUCT_NAME}</span>
      </div>
      <nav aria-label="Workspace views">
        <ul className="nav">
          {views.map((v) => {
            const Icon = ICONS[v];
            return (
              <li key={v}>
                <button type="button" className="nav__item" aria-current={view === v ? 'page' : undefined} onClick={() => onViewChange(v)}>
                  <Icon size={18} aria-hidden="true" /> {VIEW_NAMES[v]}
                </button>
              </li>
            );
          })}
        </ul>
      </nav>
      <div className="sidebar__planned">
        <p className="sidebar__heading">Planned for later phases</p>
        <ul>
          {PLANNED.map((name) => (
            <li key={name} className="planned-item">
              {name}
            </li>
          ))}
        </ul>
        <p className="sidebar__note">Not available yet.</p>
      </div>
    </aside>
  );
}

export function ViewTabs({ views, view, onViewChange }: Props) {
  return (
    <div className="view-tabs" role="tablist" aria-label="Workspace views">
      {views.map((v) => (
        <button
          key={v}
          type="button"
          role="tab"
          id={`tab-${v}`}
          aria-selected={view === v}
          aria-controls={`panel-${v}`}
          className="view-tabs__tab"
          onClick={() => onViewChange(v)}
        >
          {VIEW_NAMES[v]}
        </button>
      ))}
    </div>
  );
}
