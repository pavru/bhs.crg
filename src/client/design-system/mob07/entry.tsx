import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import { JoinPreview } from './JoinPreview';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const params = new URLSearchParams(location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="MOB-07"><JoinPreview page={params.get('page')} /></StoryProviders>,
);
