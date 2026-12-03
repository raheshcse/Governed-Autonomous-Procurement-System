import { useId } from 'react';
import { INDUSTRIES, isConfigured, type Industry } from '../../config/industries';

interface Props {
  value: Industry;
  onChange: (code: string) => void;
}

export function IndustrySelector({ value, onChange }: Props) {
  const id = useId();
  return (
    <div className="industry">
      <label className="industry__label" htmlFor={id}>
        Industry
      </label>
      <select id={id} className="industry__select" value={value.code} onChange={(e) => onChange(e.target.value)}>
        {INDUSTRIES.map((industry) => (
          <option key={industry.code} value={industry.code}>
            {industry.displayName}
            {isConfigured(industry) ? '' : ' (not yet configured)'}
          </option>
        ))}
      </select>
    </div>
  );
}
