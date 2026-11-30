import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import { PhotoOutboxPreview } from './PhotoOutboxPreview';
import { OfficePhotoPreview } from './OfficePhotoPreview';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const params = new URLSearchParams(location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;
const page = params.get('page');
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="MOB-09">
    {page?.startsWith('office-') ? <OfficePhotoPreview page={page} /> : <PhotoOutboxPreview page={page} />}
  </StoryProviders>,
);
