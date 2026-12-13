import { createRoot } from 'react-dom/client';
import { setFormatLocale } from '@/shared/format/format';
import { StoryProviders } from '../story-providers';
import { systemCatalogsMockup } from './mockup';
import VariantA from './VariantA';
import VariantB from './VariantB';
import VariantC from './VariantC';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const params = new URLSearchParams(location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
const variants = [
  { ...systemCatalogsMockup.pages[0], Component: VariantA },
  { ...systemCatalogsMockup.pages[1], Component: VariantB },
  { ...systemCatalogsMockup.pages[2], Component: VariantC },
];
const current = variants.find(variant => variant.path === params.get('page')) ?? variants[0];
const { Component } = current;

document.documentElement.dataset.theme = theme;
setFormatLocale('ru-RU');
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="UNF-02">
    <main className="mx-auto max-w-7xl min-w-0 px-3 py-4 sm:px-6 sm:py-6">
      <header className="mb-5 space-y-3">
        <h1 className="text-headline-small sm:text-headline-medium">{systemCatalogsMockup.title}</h1>
        <nav className="flex flex-wrap gap-x-4 gap-y-3 text-label-large" aria-label="Варианты макета">
          {variants.map(variant => (
            <a key={variant.path} href={`?page=${variant.path}&theme=${theme}`}
              aria-current={variant === current ? 'page' : undefined}
              className={variant === current ? 'text-on-surface font-medium' : 'text-primary underline'}>
              {variant.title}
            </a>
          ))}
        </nav>
        <p className="text-body-small text-on-surface-variant">Данные демонстрационные.</p>
      </header>
      <Component />
    </main>
  </StoryProviders>,
);
