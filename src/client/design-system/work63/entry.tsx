import { createRoot } from 'react-dom/client';
import { setFormatLocale } from '@/shared/format/format';
import { StoryProviders } from '../story-providers';
import { Preview } from './Preview';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '@fontsource/roboto/700.css';
import '../catalog.css';
import './preview.css';

const params = new URLSearchParams(location.search);
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;
setFormatLocale('ru-RU');
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="WORK-63"><Preview theme={theme} /></StoryProviders>,
);
