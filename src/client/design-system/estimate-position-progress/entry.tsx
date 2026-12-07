import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import { PositionProgressMockup } from './PositionProgressMockup';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const query = new URLSearchParams(location.search);
const page = query.get('page');
const variant = page === 'b' || page === 'c' ? page : 'a';
const theme = query.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="EstimatePositionProgress">
    <PositionProgressMockup variant={variant} />
  </StoryProviders>,
);
