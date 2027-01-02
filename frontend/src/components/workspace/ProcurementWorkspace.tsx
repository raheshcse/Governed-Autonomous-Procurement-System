import { useCallback, useMemo, useState } from 'react';
import { useCatalogue } from '../../hooks/useCatalogue';
import type { Scope } from '../../auth/types';
import type { Industry } from '../../config/industries';
import { isConfigured } from '../../config/industries';
import { productsForIndustry } from '../../utils/catalogue';
import { CataloguePanel } from '../catalogue/CataloguePanel';
import { ProductDetail } from '../catalogue/ProductDetail';
import { ChatWorkspace } from '../chat/ChatWorkspace';
import { IndustrySelector } from '../industry/IndustrySelector';

interface Props {
  industry: Industry;
  view: 'chat' | 'catalogue';
  /** Only a Requester has the assistant. */
  withChat: boolean;
  /** Where the signed-in person's role applies: the cost centres to choose from. */
  scopes: Scope[];
  onIndustryChange: (industryCode: string) => void;
}

/** The assistant and the catalogue. Both stay in memory, so a look into the catalogue does not lose the open chat. They share the industry. */
export function ProcurementWorkspace({ industry, view, withChat, scopes, onIndustryChange }: Props) {
  const costCentres = useMemo(() => [...new Set(scopes.map((s) => s.costCentreCode).filter((c) => c !== '*'))], [scopes]);
  const wholeDepartment = scopes.some((s) => s.costCentreCode === '*');
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const { state: catalogue, reload } = useCatalogue();
  const data = catalogue.status === 'ready' ? catalogue.data : null;

  const industryProducts = useMemo(() => (data && isConfigured(industry) ? productsForIndustry(data, industry) : data ? [] : null), [data, industry]);
  const selected = useMemo(() => data?.products.find((p) => p.id === selectedId) ?? null, [data, selectedId]);
  const definitions = useMemo(() => data?.categories.find((c) => c.id === selected?.category.id)?.attributeDefinitions ?? [], [data, selected]);
  const closeDetail = useCallback(() => setSelectedId(null), []);
  const selector = <IndustrySelector value={industry} onChange={onIndustryChange} />;

  return (
    <div className="workspace">
      {withChat && (
        <main id="panel-chat" className="workspace__view" tabIndex={-1} hidden={view !== 'chat'}>
          <ChatWorkspace
            costCentres={costCentres}
            wholeDepartment={wholeDepartment}
            industry={industry}
            industrySelector={view === 'chat' && selector}
            industryProducts={industryProducts}
            lookupProducts={data?.products ?? []}
            onSelectProduct={setSelectedId}
            onIndustryChange={onIndustryChange}
          />
        </main>
      )}
      <div className="workspace__view" hidden={view !== 'catalogue'}>
        <CataloguePanel industry={industry} industrySelector={view === 'catalogue' && selector} catalogue={catalogue} onReload={reload} onSelectProduct={setSelectedId} />
      </div>
      {selected && <ProductDetail product={selected} definitions={definitions} onClose={closeDetail} />}
    </div>
  );
}
