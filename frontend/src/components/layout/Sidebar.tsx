import { BookOpenText, Boxes, ClipboardList, FileChartColumn, LayoutDashboard, MessageSquare, Scale, ScrollText, UserRound, Users, X } from 'lucide-react';
import { useEffect, useRef } from 'react';
import { groupViews, VIEW_NAMES, type View } from '../../auth/views';
import { PRODUCT_NAME } from '../../config/app';

export function BrandMark() {
  return (
    <svg viewBox="0 0 32 32" width="32" height="32" aria-hidden="true" focusable="false">
      <rect width="32" height="32" rx="6" fill="#14532d" />
      <path d="M8 10h16M8 16h9M8 22h6" stroke="#f0fdf4" strokeWidth="2.4" strokeLinecap="round" />
      <path d="m17.5 21.5 2.8 2.8 5-6" fill="none" stroke="#4ade80" strokeWidth="2.6" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

const ICONS: Record<View, typeof Boxes> = {
  home: LayoutDashboard,
  chat: MessageSquare,
  catalogue: Boxes,
  orders: ClipboardList,
  accounts: Users,
  governance: Scale,
  'ledger-events': BookOpenText,
  events: ScrollText,
  report: FileChartColumn,
  account: UserRound,
};

interface Props {
  /** The pages of the signed-in role, in order. */
  views: View[];
  /** Null when the address names a page this role does not have. */
  view: View | null;
  /** On a small screen the menu lies over the page and is closed until it is asked for. */
  open: boolean;
  onClose: () => void;
  onViewChange: (view: View) => void;
}

export function Sidebar({ views, view, open, onClose, onViewChange }: Props) {
  const closeButton = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    if (!open) return;
    closeButton.current?.focus();
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose();
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [open, onClose]);

  return (
    <>
      {open && <div className="sidebar__backdrop" onClick={onClose} />}
      <aside id="menu" className={`sidebar${open ? ' sidebar--open' : ''}`} aria-label="Application">
        <div className="sidebar__brand">
          <BrandMark />
          <span className="sidebar__name">{PRODUCT_NAME}</span>
          <button ref={closeButton} type="button" className="icon-btn sidebar__close" onClick={onClose} aria-label="Close menu">
            <X size={18} aria-hidden="true" />
          </button>
        </div>
        <nav className="nav" aria-label="Workspace views">
          {groupViews(views).map((group) => (
            <div key={group.name} className="nav__group">
              <p className="nav__label">
                {group.name}
              </p>
              <ul aria-label={group.name}>
                {group.views.map((v) => {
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
            </div>
          ))}
        </nav>
      </aside>
    </>
  );
}
