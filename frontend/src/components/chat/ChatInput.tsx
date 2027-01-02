import { Send } from 'lucide-react';
import { useId, useState, type KeyboardEvent } from 'react';
import type { ChatMode } from '../../chat/types';

interface Props {
  mode: ChatMode;
  disabled: boolean;
  onSend: (text: string) => void;
}

export function ChatInput({ mode, disabled, onSend }: Props) {
  const [text, setText] = useState('');
  const id = useId();
  const canSend = text.trim().length > 0 && !disabled;

  const submit = () => {
    if (!canSend) return;
    onSend(text);
    setText('');
  };

  const onKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    // Enter sends; Shift+Enter inserts a new line. Ignore Enter while an input method is composing text.
    if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) {
      event.preventDefault();
      submit();
    }
  };

  return (
    <form
      className="composer"
      onSubmit={(e) => {
        e.preventDefault();
        submit();
      }}
    >
      <label className="sr-only" htmlFor={id}>
        Message
      </label>
      <textarea
        id={id}
        className="input composer__input"
        maxLength={2000}
        rows={2}
        value={text}
        placeholder={mode === 'agent' ? 'Say what you need, how many, and for what' : 'Search the catalogue, for example “brake pads”'}
        onChange={(e) => setText(e.target.value)}
        onKeyDown={onKeyDown}
      />
      <button type="submit" className="btn btn--primary" disabled={!canSend}>
        <Send size={16} aria-hidden="true" /> Send
      </button>
      <p className="composer__hint">Enter sends, Shift+Enter starts a new line. The assistant recommends; it never orders or approves.</p>
    </form>
  );
}
