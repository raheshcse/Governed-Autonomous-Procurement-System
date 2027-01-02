import { useEffect, useRef, useState, type ReactNode } from 'react';

export interface Column<T> {
  name: string;
  cell: (row: T) => ReactNode;
  /** "number" aligns right; "fixed" never breaks the line; "wide" keeps room for text; "action" stays in sight when the table scrolls sideways. */
  kind?: 'number' | 'fixed' | 'wide' | 'action';
}

interface Props<T> {
  label: string;
  columns: Column<T>[];
  rows: T[];
  rowKey: (row: T) => string | number;
  selected?: (row: T) => boolean;
}

/**
 * The one table of the application. On a phone each row becomes a block, with the column's name beside each value.
 * The roles are written out because browsers drop the meaning of a table when its rows are laid out as blocks.
 */
export function DataTable<T>({ label, columns, rows, rowKey, selected }: Props<T>) {
  const wrap = useRef<HTMLDivElement>(null);
  const [wide, setWide] = useState(false);
  useEffect(() => {
    const measure = () => wrap.current && setWide(wrap.current.scrollWidth > wrap.current.clientWidth);
    measure();
    window.addEventListener('resize', measure);
    return () => window.removeEventListener('resize', measure);
  }, [rows]);

  return (
    // A table that is wider than its place can be scrolled with the keyboard too.
    <div ref={wrap} className="table-wrap" {...(wide && { tabIndex: 0, role: 'region', 'aria-label': `${label}, scrolls sideways` })}>
      <table className="table" role="table" aria-label={label}>
        <thead role="rowgroup">
          <tr role="row">
            {columns.map((c) => (
              <th key={c.name} role="columnheader" scope="col" className={c.kind && `table__${c.kind}`}>
                {c.name}
              </th>
            ))}
          </tr>
        </thead>
        <tbody role="rowgroup">
          {rows.map((row) => (
            <tr key={rowKey(row)} role="row" aria-selected={selected?.(row) || undefined}>
              {columns.map((c) => {
                const value = c.cell(row);
                return (
                  <td key={c.name} role="cell" data-label={c.name} data-empty={value === null || value === '' || undefined} className={c.kind && `table__${c.kind}`}>
                    {value ?? '–'}
                  </td>
                );
              })}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
