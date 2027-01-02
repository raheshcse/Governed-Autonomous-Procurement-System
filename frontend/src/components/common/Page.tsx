import type { ReactNode } from 'react';

interface PageProps {
  /** The page's name in the address; also the target of the skip link. */
  name: string;
  title: ReactNode;
  intro?: ReactNode;
  actions?: ReactNode;
  children: ReactNode;
}

/** Every page: one title, what the page is for, and the content below. */
export function Page({ name, title, intro, actions, children }: PageProps) {
  return (
    // Focusable, so that a long page without a single control can be scrolled with the keyboard.
    <main className="page" id={`panel-${name}`} tabIndex={0}>
      <div className="page__inner">
        <header className="page__head">
          <div>
            <h1 className="page__title">{title}</h1>
            {intro && <p className="page__intro">{intro}</p>}
          </div>
          {actions && <div className="actions">{actions}</div>}
        </header>
        {children}
      </div>
    </main>
  );
}

interface PanelProps {
  title: ReactNode;
  /** The name for assistive technology when the title holds more than words. */
  label?: string;
  actions?: ReactNode;
  children: ReactNode;
}

/** A titled part of a page. */
export function Panel({ title, label, actions, children }: PanelProps) {
  return (
    <section className="panel" aria-label={label ?? (typeof title === 'string' ? title : undefined)}>
      <div className="panel__head">
        <h2 className="panel__title">{title}</h2>
        {actions}
      </div>
      {children}
    </section>
  );
}

export type FactRow = [name: string, value: ReactNode, wide?: boolean] | false | null | undefined;

/** Names and values. A value that is missing is shown as missing, not left out. */
export function Facts({ rows }: { rows: FactRow[] }) {
  return (
    <dl className="facts">
      {rows.map(
        (row) =>
          row && (
            <div key={row[0]} className={row[2] ? 'facts__wide' : undefined}>
              <dt>{row[0]}</dt>
              <dd>{row[1] ?? '–'}</dd>
            </div>
          ),
      )}
    </dl>
  );
}

export interface Stat {
  name: string;
  /** Null means that the number could not be established. That is not zero. */
  value: ReactNode;
  note?: ReactNode;
  tone?: 'red' | 'amber';
}

export function Stats({ label, stats }: { label: string; stats: Stat[] }) {
  return (
    <section aria-label={label}>
      <dl className="stats">
        {stats.map((s) => (
          <div key={s.name} className={`stat${s.tone ? ` stat--${s.tone}` : ''}`}>
            <dt>{s.name}</dt>
            <dd>{s.value ?? 'Unknown'}</dd>
            {s.note && <dd className="stat__note">{s.note}</dd>}
          </div>
        ))}
      </dl>
    </section>
  );
}

/** Counts, each with a bar in proportion to the largest one. */
export function Bars({ rows, empty }: { rows: { name: ReactNode; count: number; tone?: string; key: string }[]; empty: string }) {
  if (rows.length === 0) return <p className="muted">{empty}</p>;
  const most = Math.max(...rows.map((r) => r.count), 1);
  return (
    <ul className="bars">
      {rows.map((r) => (
        <li key={r.key} className="bars__row">
          <span>{r.name}</span>
          <span className="bars__track" aria-hidden="true">
            {r.count > 0 && <span className={`bars__fill bars__fill--${r.tone ?? 'grey'}`} style={{ width: `${(r.count / most) * 100}%` }} />}
          </span>
          <span className="bars__count">{r.count}</span>
        </li>
      ))}
    </ul>
  );
}
