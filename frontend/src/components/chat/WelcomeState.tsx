import type { Industry } from '../../config/industries';
import { isConfigured } from '../../config/industries';
import type { ChatMode } from '../../chat/types';

interface Props {
  industry: Industry;
  mode: ChatMode;
  onSuggest: (text: string) => void;
}

const EXAMPLES: Record<string, string[]> = {
  general: ['laptop', 'A4 paper', 'safety gloves'],
  'automotive-logistics': ['brake pads', 'engine oil', 'load strap'],
  healthcare: ['face masks', 'hand sanitiser', 'syringe'],
};

const AGENT_EXAMPLES: Record<string, string[]> = {
  general: ['I need 20 boxes of nitrile gloves', 'Recommend 10 office chairs under NZ$3000'],
  'automotive-logistics': ['I need 12 sets of brake pads', 'Recommend 40 litres of engine oil'],
  healthcare: ['I need 200 boxes of face masks', 'Recommend 30 bottles of hand sanitiser'],
};

export function WelcomeState({ industry, mode, onSuggest }: Props) {
  const configured = isConfigured(industry);
  const examples = (mode === 'agent' ? AGENT_EXAMPLES : EXAMPLES)[industry.code] ?? [];
  return (
    <div className="welcome">
      <h2 className="welcome__title">Procurement assistant</h2>
      <p className="welcome__lead">
        Describe what you need and the assistant searches the <strong>{industry.displayName}</strong> catalogue.
      </p>
      {mode === 'agent' ? (
        <div className="notice" role="note">
          <strong>Procurement agent (Phase 5).</strong> Requests go to the backend agent, which searches the catalogue,
          validates suppliers, stock and budget, and recommends an option. It never creates or submits an order; governance
          and approval come in later phases.
        </div>
      ) : (
        <div className="notice" role="note">
          <strong>Offline catalogue-only demonstration.</strong> No AI agent is called. Replies are plain look-ups in the
          catalogue loaded in your browser.
        </div>
      )}
      {configured ? (
        <>
          <p className="welcome__hint">{mode === 'agent' ? 'Try a request:' : 'Try a catalogue search:'}</p>
          <div className="chips">
            {examples.map((text) => (
              <button key={text} type="button" className="chip" onClick={() => onSuggest(text)}>
                {text}
              </button>
            ))}
          </div>
        </>
      ) : (
        <p className="welcome__hint">Catalogue data for {industry.displayName} is not yet configured. Choose another industry to see sample data.</p>
      )}
    </div>
  );
}
