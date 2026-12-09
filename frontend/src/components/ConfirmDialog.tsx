import { useEffect, useRef, useState, type ReactNode } from 'react';
import './ConfirmDialog.scss';

interface Props {
  title: string;
  /** Body of the dialog (summary, warnings…). */
  children?: ReactNode;
  okLabel?: string;
  cancelLabel?: string;
  /** Disables both buttons and shows the busy label on OK while the action runs. */
  busy?: boolean;
  busyLabel?: string;
  /** Icon style: 'question' (blue ?) or 'danger' (red !) for deletes and other destructive actions. */
  tone?: 'question' | 'danger';
  onConfirm: () => void;
  onCancel: () => void;
}

/**
 * Centered confirm dialog (in place of window.confirm): OK is green, Cancel is red.
 * Sits above any open Modal; Esc or a click on the backdrop cancels, OK gets focus.
 */
export function ConfirmDialog({
  title, children, okLabel = 'ยืนยัน', cancelLabel = 'ยกเลิก', busy = false, busyLabel = 'กำลังบันทึก…',
  tone = 'question', onConfirm, onCancel,
}: Props) {
  const okRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    okRef.current?.focus();
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !busy) onCancel(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [busy, onCancel]);

  return (
    <div className="confirm__backdrop" onClick={() => { if (!busy) onCancel(); }}>
      <div className="confirm" role="alertdialog" aria-modal="true" aria-labelledby="confirm-title"
        onClick={(e) => e.stopPropagation()}>
        <div className={`confirm__icon confirm__icon--${tone}`} aria-hidden="true">{tone === 'danger' ? '!' : '?'}</div>
        <h2 id="confirm-title" className="confirm__title">{title}</h2>
        {children && <div className="confirm__body">{children}</div>}
        <div className="confirm__actions">
          <button type="button" ref={okRef} className="btn confirm__btn confirm__btn--ok" disabled={busy} onClick={onConfirm}>
            ✓ {busy ? busyLabel : okLabel}
          </button>
          <button type="button" className="btn confirm__btn confirm__btn--cancel" disabled={busy} onClick={onCancel}>
            ✕ {cancelLabel}
          </button>
        </div>
      </div>
    </div>
  );
}

// ---------------------------------------------------------------------------------------------
// askConfirm(): a promise-based drop-in for window.confirm, shown by <ConfirmHost/> (mounted once
// at the app root). Usage:  if (!await askConfirm('ลบรายการนี้?'))) return;

export interface AskOptions { title?: string; okLabel?: string; cancelLabel?: string; tone?: 'question' | 'danger' }
interface Pending extends AskOptions { message: string; resolve: (ok: boolean) => void }

let show: ((p: Pending) => void) | null = null;

/** Opens the centered confirm dialog; resolves true on OK, false on Cancel / Esc / backdrop. */
export function askConfirm(message: string, opts: AskOptions = {}): Promise<boolean> {
  // Destructive wording gets the red "!" icon unless the caller says otherwise.
  const tone = opts.tone ?? (/^(ลบ|ปิดใช้งาน|ยกเลิก)/.test(message.trim()) ? 'danger' : 'question');
  return new Promise((resolve) => {
    if (!show) { resolve(window.confirm(message)); return; }   // host not mounted — fall back
    const title = opts.title ?? (/^ลบ/.test(message.trim()) ? 'ยืนยันการลบ' : 'ยืนยัน');
    show({ ...opts, title, tone, message, resolve });
  });
}

/** Renders the dialog requested by askConfirm(). Mount once, near the root. */
export function ConfirmHost() {
  const [pending, setPending] = useState<Pending | null>(null);

  useEffect(() => {
    show = (p) => setPending((cur) => { cur?.resolve(false); return p; });
    return () => { show = null; };
  }, []);

  if (!pending) return null;
  const close = (ok: boolean) => { pending.resolve(ok); setPending(null); };
  return (
    <ConfirmDialog title={pending.title ?? 'ยืนยัน'} okLabel={pending.okLabel ?? 'ตกลง'}
      cancelLabel={pending.cancelLabel} tone={pending.tone}
      onConfirm={() => close(true)} onCancel={() => close(false)}>
      <p className="confirm__message">{pending.message}</p>
    </ConfirmDialog>
  );
}