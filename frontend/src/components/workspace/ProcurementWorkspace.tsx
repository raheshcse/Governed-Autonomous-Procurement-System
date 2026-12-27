import { useCallback, useMemo, useState } from 'react';
import { useCatalogue } from '../../hooks/useCatalogue';
import type { Industry } from '../../config/industries';
import { isConfigured } from '../../config/industries';
import { productsForIndustry } from '../../utils/catalogue';
import { CataloguePanel } from '../catalogue/CataloguePanel';
import { ProductDetail } from '../catalogue/ProductDetail';
import { ChatWorkspace } from '../chat/ChatWorkspace';

interface Props {
  industry: Industry;
  view: 'chat' | 'catalogue';
  /** Only a Requester has the assistant. */
  withChat: boolean;
}

/** The assistant and the catalogue, side by side on a wide screen. Unchanged since Phase 5, except that some roles only have the catalogue. */
export function ProcurementWorkspace({ industry, view, withChat }: Props) {
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const { state: catalogue, reload } = useCatalogue();
  const data = catalogue.status === 'ready' ? catalogue.data : null;

  const industryProducts = useMemo(() => (data && isConfigured(industry) ? productsForIndustry(data, industry) : data ? [] : null), [data, industry]);
  const selected = useMemo(() => data?.products.find((p) => p.id === selectedId) ?? null, [data, selectedId]);
  const definitions = useMemo(() => data?.categories.find((c) => c.id === selected?.category.id)?.attributeDefinitions ?? [], [data, selected]);
  const closeDetail = useCallback(() => setSelectedId(null), []);

  return (
    <>
      <main className={withChat ? 'workspace' : 'workspace workspace--single'} data-view={view}>
        {withChat && (
          <div className="workspace__chat" id="panel-chat" role="tabpanel" aria-labelledby="tab-chat">
            <ChatWorkspace industry={industry} industryProducts={industryProducts} lookupProducts={data?.products ?? []} onSelectProduct={setSelectedId} />
          </div>
        )}
        <div className="workspace__catalogue" id="panel-catalogue" role="tabpanel" aria-labelledby="tab-catalogue">
          <CataloguePanel industry={industry} catalogue={catalogue} onReload={reload} onSelectProduct={setSelectedId} />
        </div>
      </main>
      {selected && <ProductDetail product={selected} definitions={definitions} onClose={closeDetail} />}
    </>
  );
}
