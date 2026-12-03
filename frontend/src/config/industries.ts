/**
 * The industry options for the dropdown.
 * The backend has no industry endpoint yet, so this mirrors the documented list in
 * backend/src/Procurement.Infrastructure/Seeding/SampleIndustries.cs: each industry owns a list of
 * category names, and an industry with no categories has no catalogue data configured yet.
 * Keep the two lists in step until an endpoint exists.
 */
export interface Industry {
  code: string;
  displayName: string;
  categoryNames: readonly string[];
  /** One short line about what the industry's sample data covers. */
  summary: string;
}

export const INDUSTRIES: readonly Industry[] = [
  {
    code: 'general',
    displayName: 'General Procurement',
    categoryNames: ['Office Supplies', 'IT Equipment', 'Safety & PPE', 'Cleaning & Facilities', 'Tools & Hardware'],
    summary: 'Everyday office, IT, safety, cleaning and tools purchasing.',
  },
  {
    code: 'automotive-logistics',
    displayName: 'Automotive & Logistics',
    categoryNames: [
      'Vehicle Parts',
      'Vehicle Service Fluids & Lubricants',
      'Workshop Consumables',
      'Workshop Tools & Equipment',
      'Fleet & Logistics Supplies',
    ],
    summary: 'Parts, service fluids, workshop consumables and tools, and fleet supplies.',
  },
  {
    code: 'healthcare',
    displayName: 'Healthcare',
    categoryNames: [
      'Medical Consumables',
      'Personal Protective Equipment',
      'Infection Control & Cleaning',
      'Medical Equipment & Accessories',
      'Healthcare Facility Supplies',
    ],
    summary: 'Medical consumables, PPE, infection control, equipment and facility supplies.',
  },
  { code: 'manufacturing', displayName: 'Manufacturing', categoryNames: [], summary: '' },
  { code: 'construction', displayName: 'Construction', categoryNames: [], summary: '' },
  { code: 'hospitality', displayName: 'Hospitality', categoryNames: [], summary: '' },
  { code: 'it-corporate', displayName: 'IT & Corporate', categoryNames: [], summary: '' },
];

export const DEFAULT_INDUSTRY_CODE = 'general';

export const isConfigured = (industry: Industry) => industry.categoryNames.length > 0;

export function findIndustry(code: string): Industry {
  return INDUSTRIES.find((i) => i.code === code) ?? INDUSTRIES[0];
}
