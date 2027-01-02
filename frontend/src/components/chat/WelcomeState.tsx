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
      <h2 className="welcome__title">What do you need to buy?</h2>
      <p className="welcome__lead">
        Describe what you need and the assistant searches the <strong>{industry.displayName}</strong> catalogue.
      </p>
      {mode === 'agent' ? (
        <p className="notice" role="note">
          <strong>Procurement agent.</strong> It searches the catalogue and recommends an option. The server checks the supplier, the stock and the budget of
          your cost centre. You decide whether to submit an order, and a human approver decides about it.
        </p>
      ) : (
        <p className="notice notice--warn" role="note">
          <strong>Offline catalogue-only demonstration.</strong> No AI agent is called. Replies are plain look-ups in the
          catalogue loaded in your browser.
        </p>
      )}
      {configured ? (
        <>
          <p className="muted">{mode === 'agent' ? 'Try a request:' : 'Try a catalogue search:'}</p>
          <div className="chips">
            {examples.map((text) => (
              <button key={text} type="button" className="btn btn--secondary btn--small" onClick={() => onSuggest(text)}>
                {text}
              </button>
            ))}
          </div>
        </>
      ) : (
        <p className="muted">Catalogue data for {industry.displayName} is not yet configured. Choose another industry to see sample data.</p>
      )}
    </div>
  );
}
