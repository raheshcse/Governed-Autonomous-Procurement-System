import { X } from 'lucide-react';
import { useEffect, useId, useRef, useState, type KeyboardEvent, type ReactNode } from 'react';
import { createPortal } from 'react-dom';
import { messageOf } from '../account/form';

const FOCUSABLE = 'a[href], button:not(:disabled), input:not(:disabled), select:not(:disabled), textarea:not(:disabled), summary, [tabindex="0"]';

interface ModalProps {
  title: string;
  /** The name for assistive technology, when it says more than the title. */
  label?: string;
  subtitle?: ReactNode;
  /** An alert dialog asks for a decision: a click beside it does not close it. */
  alert?: boolean;
  onClose: () => void;
  children: ReactNode;
}

/** A dialog over the page. The keyboard stays inside while it is open, Escape closes it, and the focus then goes back to where it was. */
export function Modal({ title, label, subtitle, alert = false, onClose, children }: ModalProps) {
  const id = useId();
  const box = useRef<HTMLDivElement>(null);

  useEffect(() => {
    const before = document.activeElement;
    const wanted = box.current?.querySelector<HTMLElement>('[data-autofocus]') ?? box.current?.querySelector<HTMLElement>(FOCUSABLE);
    wanted?.focus();
    return () => {
      if (before instanceof HTMLElement && before.isConnected) before.focus();
    };
  }, []);

  const onKeyDown = (event: KeyboardEvent) => {
    event.stopPropagation();
    if (event.key === 'Escape') onClose();
    if (event.key !== 'Tab') return;
    const all = [...(box.current?.querySelectorAll<HTMLElement>(FOCUSABLE) ?? [])];
    const [first, last] = [all[0], all[all.length - 1]];
    if (event.shiftKey ? document.activeElement === first : document.activeElement === last) {
      event.preventDefault();
      (event.shiftKey ? last : first)?.focus();
    }
  };

  return createPortal(
    <div className="overlay" onKeyDown={onKeyDown} onMouseDown={(e) => !alert && e.target === e.currentTarget && onClose()}>
      <div
        ref={box}
        className={`dialog${alert ? ' dialog--small' : ''}`}
        role={alert ? 'alertdialog' : 'dialog'}
        aria-modal="true"
        aria-label={label}
        aria-labelledby={label ? undefined : `${id}-title`}
        aria-describedby={alert ? `${id}-text` : undefined}
      >
        <div className="dialog__head">
          <div>
            <h2 id={`${id}-title`} className="dialog__title">
              {title}
            </h2>
            {subtitle && <p className="muted">{subtitle}</p>}
          </div>
          {!alert && (
            <button type="button" className="icon-btn" onClick={onClose} aria-label="Close">
              <X size={18} aria-hidden="true" />
            </button>
          )}
        </div>
        <div id={`${id}-text`} className="stack">
          {children}
        </div>
      </div>
    </div>,
    document.body,
  );
}

interface ConfirmProps {
  title: string;
  label?: string;
  children: ReactNode;
  /** What the button does, in the same words as the control that opened the dialog. */
  confirm: string;
  cancel?: string;
  danger?: boolean;
  /** The dialog closes when this succeeds. When it fails, it stays open and says why. */
  onConfirm: () => Promise<void>;
  onClose: () => void;
}

/** Asks before something that cannot be undone, or that decides something. The focus starts on the safe choice. */
export function ConfirmDialog({ title, label, children, confirm, cancel = 'Cancel', danger = false, onConfirm, onClose }: ConfirmProps) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const run = async () => {
    setBusy(true);
    setError(null);
    try {
      await onConfirm();
      onClose();
    } catch (e) {
      setError(messageOf(e));
      setBusy(false);
    }
  };

  return (
    <Modal title={title} label={label} alert onClose={() => !busy && onClose()}>
      {children}
      {error && (
        <p className="form__error" role="alert">
          {error}
        </p>
      )}
      <div className="dialog__actions">
        <button type="button" className="btn btn--secondary" data-autofocus disabled={busy} onClick={onClose}>
          {cancel}
        </button>
        <button type="button" className={`btn ${danger ? 'btn--danger' : 'btn--primary'}`} disabled={busy} onClick={() => void run()}>
          {busy ? 'Please wait…' : confirm}
        </button>
      </div>
    </Modal>
  );
}
