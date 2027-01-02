import type { OutcomeReason } from '../../api/types';

interface Props {
  title: string;
  message: string;
  reasons?: OutcomeReason[];
  nextSteps?: string[];
  tone?: 'ok' | 'warn' | 'bad';
}

/** What happened, every reason, and what to do next. The words come from the server and are the same for every product. */
export function OutcomeNotice({ title, message, reasons = [], nextSteps = [], tone }: Props) {
  return (
    <div className={`notice${tone ? ` notice--${tone}` : ''} outcome`} role="group" aria-label={title}>
      <strong>{title}</strong>
      <p>{message}</p>
      {reasons.length > 0 && (
        <ul aria-label="Reasons">
          {reasons.map((r) => (
            <li key={`${r.title} ${r.message}`}>
              <strong>{r.title}</strong> {r.message}
            </li>
          ))}
        </ul>
      )}
      {nextSteps.length > 0 && (
        <>
          <p>What you can do:</p>
          <ul aria-label="Next steps">
            {nextSteps.map((step) => (
              <li key={step}>{step}</li>
            ))}
          </ul>
        </>
      )}
    </div>
  );
}
