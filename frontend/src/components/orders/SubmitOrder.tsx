import { useState } from 'react';
import { ApiError } from '../../api/client';
import { submitOrder, type OrderDetail, type OrderStatus } from '../../api/orders';
import { hrefOf } from '../../auth/views';
import { ActionForm, TextField } from '../account/form';
import { OutcomeNotice } from './OutcomeNotice';
import { OrderStatusBadge } from './parts';

interface Props {
  recommendationId: string;
  /** The cost centre the recommendation was made for, if it was. */
  costCentreCode: string | null;
  /** To choose from when the recommendation has none. */
  costCentres: string[];
  onSubmitted?: (order: OrderDetail) => void;
  /** The server found that the recommendation is out of date. */
  onOutdated?: () => void;
}

const RESULT: Partial<Record<OrderStatus, { title: string; message: string }>> = {
  PendingApproval: { title: 'Your request has been submitted successfully.', message: 'Your request is now with an authorised approver. You can track its progress from Orders.' },
  GovernanceDenied: { title: 'Your request could not proceed.', message: 'It was not sent to an approver and nothing was ordered. Open it to see why.' },
  GovernancePending: { title: 'Your request was received.', message: 'The required checks are not finished, so it is not with an approver yet. Open it to run them again.' },
};

/** Says which order a recommendation became. There is no form any more: one recommendation can become one order only. */
export function SubmittedNotice({ id, orderNumber, status, again = false }: { id: number; orderNumber: string; status: OrderStatus; again?: boolean }) {
  const result = RESULT[status] ?? { title: 'Your request was submitted.', message: 'You can track its progress from Orders.' };
  return (
    <div className={`notice ${status === 'GovernanceDenied' || status === 'GovernancePending' ? 'notice--warn' : 'notice--ok'} outcome`} role="status">
      <strong>{again ? 'This recommendation was already submitted, so no second order was made.' : result.title}</strong>
      <p>
        Purchase order: <a href={hrefOf('orders', id)}>{orderNumber}</a> <OrderStatusBadge status={status} own />
      </p>
      <p>{result.message}</p>
    </div>
  );
}

/** The requester's own, explicit step from a recommendation to an order. Nothing is ordered until this is sent, and sending it approves nothing. */
export function SubmitOrder({ recommendationId, costCentreCode, costCentres, onSubmitted, onOutdated }: Props) {
  const [purpose, setPurpose] = useState('');
  const [chosen, setChosen] = useState(costCentres.length === 1 ? costCentres[0] : '');
  const [order, setOrder] = useState<OrderDetail | null>(null);

  if (order) {
    const { summary: s, progress } = order;
    return (
      <>
        <SubmittedNotice id={s.id} orderNumber={s.orderNumber} status={s.status} again={order.alreadySubmitted} />
        {s.status === 'GovernanceDenied' && progress && <OutcomeNotice {...progress} tone="warn" />}
      </>
    );
  }

  return (
    <ActionForm
      submit="Submit for approval"
      onSubmit={async () => {
        try {
          const result = await submitOrder(recommendationId, costCentreCode ?? (chosen.trim() || null), purpose);
          setOrder(result);
          onSubmitted?.(result);
        } catch (error) {
          if (error instanceof ApiError && error.code === 'RECOMMENDATION_STALE') onOutdated?.();
          throw error;
        }
      }}
      disabled={!purpose.trim() || (!costCentreCode && !chosen.trim())}
    >
      {!costCentreCode &&
        (costCentres.length > 0 ? (
          <label className="field">
            Cost centre that pays
            <select className="input" value={chosen} onChange={(e) => setChosen(e.target.value)}>
              <option value="">Choose…</option>
              {costCentres.map((c) => (
                <option key={c} value={c}>
                  {c}
                </option>
              ))}
            </select>
          </label>
        ) : (
          <TextField label="Cost centre that pays" value={chosen} onChange={setChosen} maxLength={40} />
        ))}
      <TextField label="What is it for?" value={purpose} onChange={setPurpose} maxLength={500} />
      <p className="field__hint">Your request will be sent to an authorised approver. Nothing will be ordered until it is approved.</p>
    </ActionForm>
  );
}
