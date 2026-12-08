import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';
import { CatalogPreview } from './CatalogPreview';
import { CatalogPreviewA } from './CatalogPreviewA';

const params = new URLSearchParams(location.search);
const page = params.get('page');
const variant = page === 'b' || page === 'c' ? page : 'a';
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;

createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="SystemManagedInstances">
    {variant === 'a'
      ? <CatalogPreviewA initialId={params.get('record') ?? ''} />
      : <CatalogPreview variant={variant} initialId={params.get('record') ?? ''} />}
  </StoryProviders>,
);
