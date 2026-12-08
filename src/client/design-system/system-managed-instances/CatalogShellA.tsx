import { useState, type ReactNode } from 'react';
import { useLocation, useNavigate } from 'react-router';
import { useMedia } from '@/shared/hooks/useMedia';
import { Avatar } from '@/shared/ui/Avatar';
import { BottomNav } from '@/shared/ui/BottomNav';
import { BrandLogo } from '@/shared/ui/Brand';
import { Icon } from '@/shared/ui/Icon';
import { ListItem } from '@/shared/ui/ListItem';
import { Modal, ModalExit } from '@/shared/ui/Modal';
import { SearchInput } from '@/shared/ui/SearchInput';
import { SectionPanel, SectionPanelDrawer, SectionRail, ShowPanelButton } from '@/shared/ui/SectionRail';
import { WorkspaceSwitcher } from '@/shared/ui/WorkspaceSwitcher';
import { Help, Notifications, Search } from '@/shared/ui/icons';
import { settingsNav, workNav } from '@/shared/ui/navConfig';
import { activeRail, buildRail } from '@/shared/ui/railSections';

const sections = buildRail(workNav, settingsNav);
const dataSection = sections.find(section => section.def.id === 'data')!;
const catalogItems = dataSection.groups.flatMap(group => group.items);
const neverPinnable = () => false;

export function CatalogShellA({ children }: { children: ReactNode }) {
  const { pathname } = useLocation();
  const navigate = useNavigate();
  const roomy = useMedia('(min-width: 1200px)');
  const [panelHidden, setPanelHidden] = useState(false);
  const [drawer, setDrawer] = useState(false);
  const [searchOpen, setSearchOpen] = useState(false);
  const [search, setSearch] = useState('');
  const active = activeRail(pathname, [...workNav, ...settingsNav]) ?? 'data';
  const panelShown = roomy && !panelHidden;
  function showPanel() {
    if (roomy) setPanelHidden(false);
    else setDrawer(true);
  }
  const panel = (onHide: () => void) => <SectionPanel def={dataSection.def} groups={dataSection.groups}
    outside={[]} pinned={[]} pinnable={neverPinnable} onHide={onHide} />;

  return <div className="flex min-h-dvh bg-surface-container-low md:h-dvh md:overflow-hidden">
    <aside className="hidden shrink-0 md:flex">
      <SectionRail sections={sections} active={active} panelHidden={!panelShown} onShowPanel={showPanel} />
      {panelShown && panel(() => setPanelHidden(true))}
    </aside>
    <SectionPanelDrawer open={drawer} onClose={() => setDrawer(false)} title="Данные">
      {panel(() => setDrawer(false))}
    </SectionPanelDrawer>
    <div className="flex min-w-0 flex-1 flex-col">
      <header className="flex h-16 shrink-0 items-center gap-1 px-2 max-md:bg-surface md:px-4">
        <BrandLogo className="size-10 text-primary md:hidden" iconSize={24} />
        {!panelShown && <span className="max-md:hidden"><ShowPanelButton onShow={showPanel} /></span>}
        <WorkspaceSwitcher />
        <button type="button" onClick={() => setSearchOpen(true)}
          className="@container ms-1 me-auto flex h-14 min-w-14 max-w-180 flex-1 items-center gap-3 overflow-hidden rounded-full bg-surface-container-high px-4 text-body-large text-on-surface-variant state-layer focus-ring md:ms-3">
          <Icon icon={Search} size={24} className="shrink-0" />
          <span className="min-w-0 flex-1 truncate text-left @max-[8rem]:sr-only">Найти счёт, стройку или действие</span>
          <kbd className="hidden shrink-0 rounded-xs border border-outline-variant px-1.5 text-label-small @[14rem]:inline">Ctrl K</kbd>
        </button>
        <span className="hidden size-10 place-items-center text-on-surface-variant md:grid"><Icon icon={Notifications} size={24} /></span>
        <span className="hidden size-10 place-items-center text-on-surface-variant md:grid"><Icon icon={Help} size={24} /></span>
        <Avatar name="Александр Потоцкий" className="size-9 shrink-0 text-body-medium" />
      </header>
      <main className="min-h-0 flex-1 bg-surface md:overflow-auto md:rounded-tl-lg">{children}</main>
      <BottomNav sections={sections.filter(section => !section.def.admin)} active={active} />
    </div>
    <Modal open={searchOpen} title="Поиск по приложению" onOpenChange={setSearchOpen} footer={<ModalExit>Закрыть</ModalExit>}>
      <SearchInput autoFocus value={search} onChange={setSearch} />
      {catalogItems.filter(item => item.label.toLocaleLowerCase().includes(search.toLocaleLowerCase()))
        .map(item => <ListItem key={item.to} headline={item.label} icon={item.icon} onClick={() => {
          void navigate(item.to);
          setSearchOpen(false);
        }} />)}
    </Modal>
  </div>;
}
