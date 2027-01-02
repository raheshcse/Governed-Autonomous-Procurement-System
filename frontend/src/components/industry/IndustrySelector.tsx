import { INDUSTRIES, isConfigured, type Industry } from '../../config/industries';

interface Props {
  value: Industry;
  onChange: (code: string) => void;
}

export function IndustrySelector({ value, onChange }: Props) {
  return (
    <label className="toggle">
      Industry
      <select className="input" value={value.code} onChange={(e) => onChange(e.target.value)}>
        {INDUSTRIES.map((industry) => (
          <option key={industry.code} value={industry.code}>
            {industry.displayName}
            {isConfigured(industry) ? '' : ' (not yet configured)'}
          </option>
        ))}
      </select>
    </label>
  );
}
