import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import { access } from '../story-api';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';
import { DefinitionsPreview } from './DefinitionsPreview';
import { NoticeSlotProvider } from './protection';
import { initialDefinitionRoute } from './preview';
import { installDefinitionMock } from './runtime-mock';

const params = new URLSearchParams(location.search);
const page = params.get('page');
const variant = page === 'b' || page === 'c' ? page : 'a';
const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
const writable = params.get('access') !== 'reader';
const fixturePermissions = [...new Set([...access.permissions.flat(), 'core.types.read', 'core.catalog.read'])];
const accountAccess = {
  ...access, permissions: fixturePermissions.filter(permission => writable || !permission.endsWith('.edit')),
};
document.documentElement.dataset.theme = theme;
installDefinitionMock(writable);

createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="SystemManagedDefinitions" initialEntry={initialDefinitionRoute(params)}
    accountAccess={accountAccess} navigationGuard>
    <NoticeSlotProvider>
      <DefinitionsPreview variant={variant} theme={theme} writable={writable} />
    </NoticeSlotProvider>
  </StoryProviders>,
);
