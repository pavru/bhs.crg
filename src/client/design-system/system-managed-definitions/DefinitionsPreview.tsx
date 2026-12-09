import { Route, Routes, useLocation, useSearchParams } from 'react-router';
import { ClassificationTreesPage } from '@/features/common-data/ClassificationTreesPage';
import { DocumentTypesPage } from '@/features/settings/DocumentTypesPage';
import { FieldMappingPage } from '@/features/settings/FieldMappingPage';
import { PrimitiveTypesPage } from '@/features/settings/PrimitiveTypesPage';
import { BrandLogo } from '@/shared/ui/Brand';
import { Button, IconButton } from '@/shared/ui/Button';
import { DarkMode, LightMode } from '@/shared/ui/icons';
import { useGuardedLeave, useGuardedNavigate } from '@/shared/ui/NavigationGuard';
import { Select, SelectItem } from '@/shared/ui/Select';
import { definitionIds } from './runtime-fixtures';
import { variantNames, type Variant } from './model';
import { fixtureRoute, fixtures } from './preview';

const areas = [
  ['/composite-types', 'Составные типы'],
  ['/document-types', 'Типы документов'],
  ['/field-types', 'Типы полей'],
  ['/field-mapping', 'Сопоставление полей'],
] as const;

export function DefinitionsPreview({ variant, theme, writable }: {
  variant: Variant; theme: 'light' | 'dark'; writable: boolean;
}) {
  const location = useLocation();
  const [params] = useSearchParams();
  const leave = useGuardedLeave();
  const navigate = useGuardedNavigate();
  const fixture = fixtures.find(item => definitionIds[item.key] === params.get('type'));
  function reload(patch: { theme?: 'light' | 'dark'; variant?: Variant; writable?: boolean }) {
    leave(() => {
      const url = new URL(window.location.href);
      url.searchParams.set('page', patch.variant ?? variant);
      url.searchParams.set('theme', patch.theme ?? theme);
      const access = patch.writable ?? writable;
      if (access) url.searchParams.delete('access');
      else url.searchParams.set('access', 'reader');
      if (fixture) url.searchParams.set('type', fixture.key);
      if (location.pathname === '/field-mapping') url.searchParams.set('view', 'mapping');
      else url.searchParams.delete('view');
      window.location.assign(url.href);
    });
  }
  return <div className="flex h-dvh flex-col overflow-hidden bg-surface text-on-surface">
    <header className="z-10 shrink-0 border-b border-outline-variant bg-surface-container-low px-3 py-2 md:px-5">
      <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
        <div className="flex flex-1 items-center gap-2">
          <BrandLogo className="size-8 shrink-0 text-primary" iconSize={24} />
          <span className="text-title-small">Настройка типов · макеты</span>
        </div>
        <IconButton label={theme === 'dark' ? 'Светлая тема' : 'Тёмная тема'} icon={theme === 'dark' ? LightMode : DarkMode}
          onClick={() => reload({ theme: theme === 'dark' ? 'light' : 'dark' })} />
        <nav aria-label="Варианты защиты" className="order-last flex w-full flex-wrap gap-1 md:order-none md:w-auto">
          {(Object.keys(variantNames) as Variant[]).map((id, index) => <Button key={id}
            variant={id === variant ? 'tonal' : 'text'} aria-current={id === variant ? 'page' : undefined}
            aria-label={variantNames[id]} onClick={() => reload({ variant: id })}>
            <span className="md:hidden">{['А', 'Б', 'В'][index]}</span>
            <span className="hidden md:inline">{variantNames[id]}</span>
          </Button>)}
        </nav>
      </div>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <nav aria-label="Штатные страницы" className="flex flex-wrap gap-1">
          {areas.map(([to, label]) => <Button key={to} variant={location.pathname === to ? 'tonal' : 'text'}
            onClick={() => navigate(to)}>{label}</Button>)}
        </nav>
        <div className="flex w-full flex-wrap gap-2 sm:w-auto">
          <div className="min-w-0 flex-1 sm:w-50">
            <Select density="dense" label="Демонстрационный тип" value={fixture?.key} placeholder="Выберите пример" onValueChange={key => {
              const next = fixtures.find(item => item.key === key);
              if (next) navigate(fixtureRoute(next));
            }}>
              {fixtures.map(item => <SelectItem key={item.key} value={item.key}>{item.name}</SelectItem>)}
            </Select>
          </div>
          <div className="min-w-0 flex-1 sm:w-42">
            <Select density="dense" label="Права в макете" value={writable ? 'editor' : 'reader'} onValueChange={value => reload({ writable: value === 'editor' })}>
              <SelectItem value="editor">С правом правки</SelectItem>
              <SelectItem value="reader">Только просмотр</SelectItem>
            </Select>
          </div>
        </div>
      </div>
    </header>
    <main className="relative flex min-h-0 min-w-0 flex-1 flex-col overflow-auto">
      <Routes>
        <Route path="/composite-types/*" element={<DocumentTypesPage key="composite" kind="Composite" />} />
        <Route path="/document-types/*" element={<DocumentTypesPage key="document" kind="Document" />} />
        <Route path="/field-types" element={<PrimitiveTypesPage />} />
        <Route path="/field-mapping" element={<FieldMappingPage />} />
        <Route path="/common-data/classification-trees" element={<ClassificationTreesPage />} />
        <Route path="*" element={<DocumentTypesPage key="fallback" kind="Composite" />} />
      </Routes>
    </main>
  </div>;
}
