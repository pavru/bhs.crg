import { createRoot } from 'react-dom/client';
import { StoryProviders } from '../story-providers';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../catalog.css';
import { TreePreview } from './TreePreview';

const variantTitles = { a: 'Из строки перечисления', b: 'Из общих данных', c: 'Дерево рядом со списком' };
const query = new URLSearchParams(location.search);
const page = query.get('page');
const variant = page === 'b' || page === 'c' ? page : 'a';
const theme = query.get('theme') === 'dark' ? 'dark' : 'light';
document.documentElement.dataset.theme = theme;
document.title = `Деревья групп · ${variantTitles[variant]}`;
createRoot(document.getElementById('root')!).render(
  <StoryProviders theme={theme} component="ClassificationTrees">
    <TreePreview variant={variant} />
  </StoryProviders>,
);
