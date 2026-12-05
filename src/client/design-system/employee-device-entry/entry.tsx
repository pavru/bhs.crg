import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import { EmployeeDevicePreview } from './EmployeeDevicePreview';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';

const params = new URLSearchParams(location.search);
const page = params.get('page');
const variant = page === 'tab' || page === 'panel' ? page : 'block';
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;

createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="EmployeeDeviceEntry">
    <EmployeeDevicePreview variant={variant} />
  </StoryProviders>,
);
