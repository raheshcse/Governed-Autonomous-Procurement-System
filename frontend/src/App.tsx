import { useCallback, useMemo, useState } from 'react';
import { ChatWorkspace } from './components/chat/ChatWorkspace';
import { ProductDetail } from './components/catalogue/ProductDetail';
import { CataloguePanel } from './components/catalogue/CataloguePanel';
import { IndustrySelector } from './components/industry/IndustrySelector';
import { BrandMark, Sidebar, ViewTabs, type View } from './components/layout/Sidebar';
import { DEFAULT_INDUSTRY_CODE, findIndustry, isConfigured } from './config/industries';
import { PRODUCT_NAME } from './config/app';
import { useCatalogue } from './hooks/useCatalogue';
import { productsForIndustry } from './utils/catalogue';

export default function App() {
  const [industryCode, setIndustryCode] = useState(DEFAULT_INDUSTRY_CODE);
  const [view, setView] = useState<View>('chat');
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const { state: catalogue, reload } = useCatalogue();

  const industry = findIndustry(industryCode);
  const data = catalogue.status === 'ready' ? catalogue.data : null;

  const industryProducts = useMemo(() => (data && isConfigured(industry) ? productsForIndustry(data, industry) : data ? [] : null), [data, industry]);
  const selected = useMemo(() => data?.products.find((p) => p.id === selectedId) ?? null, [data, selectedId]);
  const definitions = useMemo(() => data?.categories.find((c) => c.id === selected?.category.id)?.attributeDefinitions ?? [], [data, selected]);
  const closeDetail = useCallback(() => setSelectedId(null), []);

  return (
    <div className="app">
      <Sidebar view={view} onViewChange={setView} />
      <div className="main">
        <header className="topbar">
          <div className="topbar__brand">
            <BrandMark />
            <span className="topbar__name">{PRODUCT_NAME}</span>
          </div>
          <IndustrySelector value={industry} onChange={setIndustryCode} />
        </header>
        <ViewTabs view={view} onViewChange={setView} />
        <main className="workspace" data-view={view}>
          <div className="workspace__chat" id="panel-chat" role="tabpanel" aria-labelledby="tab-chat">
            <ChatWorkspace industry={industry} industryProducts={industryProducts} lookupProducts={data?.products ?? []} onSelectProduct={setSelectedId} />
          </div>
          <div className="workspace__catalogue" id="panel-catalogue" role="tabpanel" aria-labelledby="tab-catalogue">
            <CataloguePanel industry={industry} catalogue={catalogue} onReload={reload} onSelectProduct={setSelectedId} />
          </div>
        </main>
      </div>
      {selected && <ProductDetail product={selected} definitions={definitions} onClose={closeDetail} />}
    </div>
  );
}
