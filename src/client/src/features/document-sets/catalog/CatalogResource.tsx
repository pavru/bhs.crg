import { useState } from 'react';
import { useSearchParams } from 'react-router';
import { Icon } from '@/shared/ui/Icon';
import { Apartment, Close, Database, Description, KeyboardArrowDown, KeyboardArrowUp, Layers } from '@/shared/ui/icons';
import { toggleInSet } from '@/shared/utils/toggleInSet';
import { Modal } from '@/shared/ui/Modal';
import { Button, IconButton } from '@/shared/ui/Button';
import { SearchInput } from '@/shared/ui/SearchInput';
import { EmptyState } from '@/shared/ui/EmptyState';
import { ConfirmDialog, type RefusalExit } from '@/shared/ui/ConfirmDialog';
import { purgeOffered, type PurgeOffer } from '@/shared/api/recordPurge';
import { PurgeRecordDialog } from './PurgeRecordDialog';
import { workPlanItemPurgeOffered, type WorkPlanItemPurgeOffer } from '@/shared/api/workPlanItemPurge';
import { WorkPlanItemPurgeDialog } from './WorkPlanItemPurgeDialog';
import { PickRow } from './PickRow';
import { usePurgeBatchControls } from './usePurgeBatchControls';
import {
  useListCommonData, useCommonDataForScope, archiveOffered, ownDoorRoot, recordWritePermission, WORK_TYPE_CODE,
} from '@/shared/api/commonData';
import { useCan } from '@/shared/api/access';
import { CLASSIFICATION_GROUP_TYPE_ID } from '@/shared/api/classificationTrees';
import type { DocumentTypeListItem } from '@/shared/api/documentTypes';
import { apiError, isConflict } from '@/shared/utils/apiError';
import type { CommonDataEntry, CatalogScope } from '@/shared/api/types';
import { SCOPE_LABELS } from '@/shared/api/types';
import { FUNCTIONAL_TAG } from '@/shared/api/tags';
import { CatalogEntryForm } from './index';
import { ObjectRow } from './ObjectsByTypeList';
import { ArchivedRows } from '@/shared/ui/ArchivedRows';
import { EditEntryForm } from './EditEntryForm';
import { useCatalogRecordActions } from './useCatalogRecordActions';
import { groupObjectsByType, entryMatchesQuery } from './objectsByType';
import { ProfileDetail } from './ProfileDetail';
import { ListItem } from '@/shared/ui/ListItem';
import { CountText } from '@/shared/ui/CountText';
import type { IconDef } from '@/shared/ui/icons/types';
import { CATALOG_RECORD } from '@/shared/ui/recordRoutes';
import { StatusText } from '@/shared/ui/StatusText';
import { Card } from '@/shared/ui/Card';
import { TextField } from '@/shared/ui/TextField';
import { useWorkTypeBranch } from '@/shared/api/workTypeGroups';
import { WorkTypeGroupFilter } from './WorkTypeGroupFilter';
import { WorkTypeMemberships } from './WorkTypeGroupForms';
import { WorkTypeGroupTable } from './WorkTypeGroupTable';
import { NOMENCLATURE_DIRECTORY, useNomenclatureBranch, useNomenclatureContext } from '@/shared/api/nomenclatureGroups';
import { NomenclatureGroupSheet } from '../../common-data/NomenclatureGroupSheet';
import { CatalogClassificationGroupEditor } from '../../common-data/CatalogClassificationGroupEditor';
import { useCatalogBatchPermission, type CatalogType, type SystemCatalog } from '@/shared/api/systemCatalog';
import { CatalogGroupCard, CatalogGroupRows, CatalogGroupTreeFilter, GroupCatalogAdd } from './CatalogGroupView';
import { CatalogRecordReadView } from './CatalogRecordReadView';
import { catalogEditor } from './catalogInstanceEditors';

export { EditEntryForm } from './EditEntryForm';

const NO_TYPE = '__no_type__';
const WORK_TYPE_DIRECTORY = '__work-type__';
const PROFILE = '__profile__';
/** Тэг профиль-типа и ключ в шаблоне (data.уровень.<key>) по уровню (issue #258). System — нет профиля. */
const PROFILE_TAG: Partial<Record<CatalogScope, string>> = {
  Construction: FUNCTIONAL_TAG.profileConstruction,
  Section: FUNCTIONAL_TAG.profileSection,
  Set: FUNCTIONAL_TAG.profileSet,
};
const PROFILE_KEY: Partial<Record<CatalogScope, string>> = {
  Construction: 'стройка', Section: 'раздел', Set: 'комплект',
};
/** Порог, с которого над списком типов появляется мини-поиск (NN/g: фасеты с поиском при большом числе). */
const TYPE_SEARCH_THRESHOLD = 12;
const isLive = (e: CommonDataEntry) => !e.archived;

/**
 * Богатый браузер каталога общих данных для ЛЮБОГО scope (issue #210, ось видимости): слева — вертикальный
 * рейл типов со счётчиками («Все записи» + типы, мини-поиск при большом числе; вариант B — рейл живёт ВНУТРИ
 * компонента, один на всех 4 уровнях), справа — поиск + записи (все группами / выбранный тип плоско).
 * Выбранный тип — в URL (`?type=id`, deep-link). Область выражается положением, заголовок даёт вызывающий.
 */
export function CatalogResource({ scope, scopeId, allDocTypes, system, projectionUnavailable = false }: {
  scope: CatalogScope; scopeId: string | null; allDocTypes: DocumentTypeListItem[]; system?: SystemCatalog;
  projectionUnavailable?: boolean;
}) {
  const [addOpen, setAddOpen] = useState(false);
  const [editEntry, setEditEntry] = useState<CommonDataEntry | null>(null);
  const [search, setSearch] = useState('');
  const [typeSearch, setTypeSearch] = useState('');
  const [expandedTypes, setExpandedTypes] = useState<Set<string>>(new Set());
  const [deleteTarget, setDeleteTarget] = useState<CommonDataEntry | null>(null);
  const [purging, setPurging] = useState<{ target: CommonDataEntry; offer: PurgeOffer } | null>(null);
  const [purgingPlanItems, setPurgingPlanItems] = useState<{ target: CommonDataEntry; offer: WorkPlanItemPurgeOffer } | null>(null);
  if (projectionUnavailable) {
    if (deleteTarget) setDeleteTarget(null);
    if (purging) setPurging(null);
    if (purgingPlanItems) setPurgingPlanItems(null);
  }

  // Выбранный тип — в URL (?type=id), deep-link/back-forward. Пустой = «Все записи».
  const [searchParams, setSearchParams] = useSearchParams();
  const filterTypeId = searchParams.get('type') ?? '';
  const groupDirectory = !!system && filterTypeId === CLASSIFICATION_GROUP_TYPE_ID;
  const [groupEditorEntry, setGroupEditorEntry] = useState<CommonDataEntry | null>();
  const groupTree = groupDirectory ? searchParams.get('tree') ?? '' : '';
  const groupsById = new Map(system?.groups.map(group => [group.id, group]));
  const typesById = new Map(system?.types.map(type => [type.id, type]));
  const treeChoices = system?.trees.filter(tree => catalogEditor(tree.createEditor) === 'group') ?? [];
  const setParameter = (name: string, value: string) => setSearchParams(prev => {
    const next = new URLSearchParams(prev);
    if (value) next.set(name, value); else next.delete(name);
    return next;
  }, { replace: true });
  const nomenclatureBranch = searchParams.get('branch') ?? '';
  const setNomenclatureBranch = (id: string) => setParameter('branch', id);
  const nomenclature = useNomenclatureContext(scope === 'System');
  const nomenclatureTypes = new Map(nomenclature.data?.types.map(type => [type.id, type.name]));
  const isNomenclature = scope === 'System'
    && (filterTypeId === NOMENCLATURE_DIRECTORY || nomenclatureTypes.has(filterTypeId));
  const activeNomenclatureBranch = isNomenclature && nomenclature.data?.status === 'ready' ? nomenclatureBranch : '';
  const nomenclatureRows = useNomenclatureBranch(activeNomenclatureBranch);
  const [workBranch, setWorkBranch] = useState('');
  const [inspectedId, setInspectedId] = useState('');
  const setFilterTypeId = (id: string) => setSearchParams(prev => {
    const next = new URLSearchParams(prev);
    if (id) next.set('type', id); else next.delete('type');
    next.delete('branch');
    next.delete('tree');
    next.delete('treePanel');
    next.delete(CATALOG_RECORD.param);
    return next;
  }, { replace: true });

  // Запись, названная адресом (`?entry=id`, issue #1517): её открывает «Открыть в справочнике» из карточки
  // позиции в окне выбора. Закрыли окно — параметр снят, иначе обновление страницы открыло бы её снова.
  const linkedId = searchParams.get(CATALOG_RECORD.param);
  const unlink = () => setSearchParams(prev => {
    const next = new URLSearchParams(prev);
    next.delete(CATALOG_RECORD.param);
    return next;
  }, { replace: true });

  function toggleType(id: string) {
    setExpandedTypes(prev => toggleInSet(prev, id));
  }

  // Страница справочника — показ: архивные записи на месте (issue #1185).
  const { data: records = [], isLoading } = useListCommonData({
    purpose: 'display', scope, scopeId: scopeId ?? undefined, enabled: !system,
  });
  const entries = system?.entries ?? records.filter(entry => entry.compositeTypeId !== CLASSIFICATION_GROUP_TYPE_ID);
  // Пул для резолва прокси-цели: вся scope-цепочка (текущий уровень + предки) — кросс-scope прокси (#89).
  // Показ: цель уже стоящей ссылки обязана найтись и тогда, когда она в архиве.
  const { data: scopeChain = [] } = useCommonDataForScope({ scope, scopeId, purpose: 'display' });
  const linked = linkedId ? entries.find(e => e.id === linkedId) ?? null : null;
  const groupLinked = linked?.compositeTypeId === CLASSIFICATION_GROUP_TYPE_ID ? linked : null;
  const shownEntry = editEntry ?? (groupLinked ? null : linked);
  const inspectGroup = (entry: CommonDataEntry) => setParameter(CATALOG_RECORD.param, entry.id);

  const compositeTypes = allDocTypes.filter(dt => dt.kind === 'Composite' && dt.id !== CLASSIFICATION_GROUP_TYPE_ID);
  const documentTypes = allDocTypes.filter(dt => dt.kind === 'Document' && !dt.isAbstract);
  const visibleTypes: CatalogType[] = system?.types ?? [...compositeTypes, ...documentTypes];
  const isDocType = (id: string) => visibleTypes.some(dt => dt.id === id && dt.kind === 'Document');
  const can = useCan();
  const mayAdd = system ? can.permission('core.types.read') && system.createTypeIds.length > 0
    : !isNomenclature || can.permission('core.catalog.edit');
  const canCreateGroup = !!system && (!filterTypeId || groupDirectory)
    && treeChoices.some(tree => !groupTree || groupTree === tree.code);
  const addControl = <GroupCatalogAdd ordinary={mayAdd && !groupDirectory} group={canCreateGroup}
    onAdd={() => setAddOpen(true)} onAddGroup={() => setGroupEditorEntry(null)} />;
  const { doorOf, canEdit, canDelete, canArchive, archive, archiveAction, deletePending, removeEntry } =
    useCatalogRecordActions(allDocTypes, system ? typesById : undefined);

  // Профиль уровня (issue #258): составной тип, помеченный тэгом profile-* для этого scope, — его
  // единственный объект здесь несёт «данные уровня», амбиентно попадающие в шаблон (data.уровень.<key>).
  const profileTag = PROFILE_TAG[scope];
  const profileKey = PROFILE_KEY[scope];
  const profileType = profileTag
    ? compositeTypes.find(t => (((t.schema as { tags?: string[] }).tags) ?? []).includes(profileTag))
    : undefined;
  // Только действующая (ревью PR #1226): архивная запись профиль-типа профилем не назначается, и
  // взять её здесь значило бы показывать и править под «Данные уровня» не тот объект.
  const profileObject = profileType ? entries.find(e => e.compositeTypeId === profileType.id && isLive(e)) : undefined;
  // Профиль не смешиваем с обычными записями (рейл/список/«Все записи»).
  const normalEntries = profileObject ? entries.filter(e => e.id !== profileObject.id) : entries;

  // Рейл типов: счётчики по всем записям уровня (независимо от текстового поиска и выбранного типа).
  const rail = groupObjectsByType(normalEntries, visibleTypes);
  const tq = typeSearch.trim().toLowerCase();
  const railGroups = tq ? rail.groups.filter(g => g.type.name.toLowerCase().includes(tq)) : rail.groups;

  const selectedType = filterTypeId && filterTypeId !== NO_TYPE
    ? visibleTypes.find(t => t.id === filterTypeId) : undefined;
  const workTypeRoot = system
    ? typesById.get(system.workTypeRootId ?? '') ?? compositeTypes.find(t => t.id === system.workTypeRootId)
    : ownDoorRoot(allDocTypes, WORK_TYPE_CODE);
  const workTypeRootId = system ? system.workTypeRootId ?? undefined : workTypeRoot?.id;
  const workTypeIds = new Set(system?.workTypeTypeIds);
  const inWorkTypeFamily = (e: { compositeTypeId: string }) =>
    system ? workTypeIds.has(e.compositeTypeId) : doorOf(e) === WORK_TYPE_CODE;
  const liveWorkTypeCount = normalEntries.filter(e => isLive(e) && inWorkTypeFamily(e)).length;
  const showEmptyWorkTypes = workTypeRoot && !rail.groups.some(g => g.type.id === workTypeRoot.id)
    && (scope === 'System' || liveWorkTypeCount > 0) && workTypeRoot.name.toLowerCase().includes(tq);
  const wholeWorkTypeFamily = filterTypeId === WORK_TYPE_DIRECTORY || filterTypeId === workTypeRootId;
  const workTypeDirectory = wholeWorkTypeFamily || (!!selectedType && (system?.workTypeRecordTypeIds
    ? system.workTypeRecordTypeIds.includes(selectedType.id) : inWorkTypeFamily({ compositeTypeId: selectedType.id })));
  const branch = workTypeDirectory ? (system ? searchParams.get('branch') ?? '' : workBranch) : '';
  const branchRows = useWorkTypeBranch(branch, scope, scopeId);
  const batchPermission = useCatalogBatchPermission(scope === 'System', selectedType);
  const batch = usePurgeBatchControls({
    scope, scopeId, type: groupDirectory ? undefined : selectedType,
    enabled: batchPermission.enabled,
    permissionsPending: projectionUnavailable || batchPermission.pending,
  });

  // Записи справа: фильтр по тексту + выбранному типу.
  const matchType = (e: CommonDataEntry) =>
    !filterTypeId ? true
      : filterTypeId === NOMENCLATURE_DIRECTORY ? nomenclatureTypes.has(e.compositeTypeId)
      : filterTypeId === NO_TYPE ? !system && !visibleTypes.some(t => t.id === e.compositeTypeId)
        : wholeWorkTypeFamily && !batch.picked ? inWorkTypeFamily(e) : e.compositeTypeId === filterTypeId;
  // Текстовый матч комплексный (issue #249): имя записи + имя типа + значения скалярных полей — см.
  // entryMatchesQuery. Раньше искали только по displayName (искали «орга» → тип «Организация» не находился).
  const matchText = (e: CommonDataEntry) =>
    entryMatchesQuery(e, visibleTypes.find(t => t.id === e.compositeTypeId)?.name ?? nomenclatureTypes.get(e.compositeTypeId), search)
      || (groupsById.get(e.id)?.path.join(' / ').toLowerCase().includes(search.trim().toLowerCase()) ?? false);
  const filtered = normalEntries.filter(e => matchText(e) && matchType(e) && (!branch || branchRows.data?.has(e.id))
    && (!isNomenclature || !nomenclatureBranch || nomenclatureRows.data?.has(e.id))
    && (!groupTree || groupsById.get(e.id)?.tree === groupTree))
    .sort((a, b) => {
      const typeCmp = (visibleTypes.find(t => t.id === a.compositeTypeId)?.name ?? '').localeCompare(
        visibleTypes.find(t => t.id === b.compositeTypeId)?.name ?? '');
      return typeCmp !== 0 ? typeCmp : a.displayName.localeCompare(b.displayName);
    });
  const { groups, noType } = groupObjectsByType(filtered, visibleTypes);

  const inspected = workTypeDirectory && !batch.picked
    ? filtered.find(entry => entry.id === inspectedId) ?? filtered.find(isLive) : undefined;

  // При поиске группы раскрыты все (ревью PR #1226): совпадение в свёрнутой группе — тем более
  // архивное, которого нет и в её счётчике, — читалось бы как «такой записи нет».
  const searching = !!search.trim();
  const groupRows = (items: CommonDataEntry[]) => <CatalogGroupRows entries={items} groups={groupsById}
    selectedId={groupLinked?.id} onSelect={inspectGroup} searching={searching} table={groupDirectory} />;
  const row = (entry: CommonDataEntry, siblings: CommonDataEntry[], border: boolean) => batch.picked ? (
    <PickRow key={entry.id} entry={entry} checked={batch.picked.has(entry.id)}
      onToggle={() => batch.toggle(entry.id)} className={border ? 'border-t border-surface-container' : ''} />
  ) : (
    <ObjectRow key={entry.id} entry={entry} siblings={siblings} resolvePool={scopeChain}
      onEdit={setEditEntry} readOnly={!!system && !canEdit(entry)}
      onDelete={canDelete(entry) ? setDeleteTarget : undefined} deleteDisabled={deletePending}
      onArchive={archiveAction(entry)} archiveDisabled={archive.pending}
      showPreview className={border ? 'border-t border-surface-container' : ''} />
  );
  // Список одной группы: действующие, под ними — свёрнутое «В архиве: N». При поиске архив раскрыт:
  // совпавшая архивная запись обязана быть на виду, иначе её заведут второй раз.
  const rows = (items: CommonDataEntry[]) => {
    const live = items.filter(isLive);
    const gone = items.filter(e => e.archived);
    return (
      <>
        {live.length === 0 && <p className="px-4 py-3 text-body-medium text-on-surface-variant">Действующих записей нет.</p>}
        {live.map((e, idx) => row(e, items, idx > 0))}
        <ArchivedRows count={gone.length} forceOpen={searching || !!batch.picked}>
          {gone.map(e => row(e, items, true))}
        </ArchivedRows>
      </>
    );
  };
  // Отказ в удалении: есть ли у человека другой путь. Занятую запись предлагаем отправить в архив —
  // по полю ответа; у записи, которая уже там, выхода нет и не нужно — так и говорим.
  const refusalExit = (e: unknown, target: CommonDataEntry): RefusalExit | null => {
    if (!isConflict(e)) return null;
    const secondary = purgeExit(e, target);
    if (target.archived)
      return { note: 'Запись уже в архиве: в списках выбора её нет. Больше ничего делать не нужно.', secondary };
    if (!canArchive(target) || !archiveOffered(e)) return secondary ? { note: null, secondary } : null;
    return {
      note: 'Запись можно отправить в архив: из списков выбора она пропадёт, а в уже сохранённых документах и счетах останется.',
      action: {
        label: 'Отправить в архив', errorTitle: 'Не удалось отправить в архив',
        onConfirm: () => archive.set(target, true),
      },
      secondary,
    };
  };
  // Жёсткий выход (issue #1187): запись держат только данные выключенного модуля, и убрать ссылку
  // негде. По ПОЛЮ ответа, как и архив. Права нет — строка без кнопки: выход есть, и молчать о нём
  // нельзя, а кнопка привела бы к отказу.
  const purgeExit = (e: unknown, target: CommonDataEntry): RefusalExit['secondary'] => {
    const planItems = workPlanItemPurgeOffered(e);
    if (planItems) return {
      note: `Строек: ${planItems.constructions}. Теряемых ссылок: ${planItems.references}.`,
      action: {
        label: 'Удалить позиции перечня…',
        onClick: () => { setDeleteTarget(null); setPurgingPlanItems({ target, offer: planItems }); },
      },
    };
    const offer = purgeOffered(e);
    if (!offer) return undefined;
    if (!offer.allowed) return { note: 'Удалить запись, потеряв ссылки, может администратор.' };
    return {
      note: 'Запись можно удалить совсем — ссылки будут потеряны.',
      action: {
        label: 'Удалить, потеряв ссылки…',
        // Не диалог поверх диалога: отказ закрывается, у жёсткого выхода своё окно и своё подтверждение.
        onClick: () => { setDeleteTarget(null); setPurging({ target, offer }); },
      },
    };
  };

  return (
    <div className={scope === 'System'
      ? 'grid gap-5 @2xl/catalog:grid-cols-[auto_minmax(0,1fr)] @2xl/catalog:items-start'
      : 'flex gap-5 items-start'}>
      {/* Рейл типов */}
      {!projectionUnavailable && <aside className={scope === 'System' ? 'w-full shrink-0 @2xl/catalog:sticky @2xl/catalog:top-0 @2xl/catalog:w-48 @2xl/catalog:self-start' : 'w-48 shrink-0 sticky top-0 self-start'}>
        {rail.groups.length > TYPE_SEARCH_THRESHOLD && (
          <div className="mb-1 px-1">
            {/* Плотное поле, а не search bar: рейл в 192 px, и поле 56 в нём было бы выше пунктов. */}
            <TextField density="dense" label="Поиск типа" placeholder="Тип…" value={typeSearch}
              onChange={e => setTypeSearch(e.target.value)}
              trailing={typeSearch ? <IconButton label="Очистить" onClick={() => setTypeSearch('')} icon={Close} /> : undefined} />
          </div>
        )}
        {profileType && (
          <TypeNavItem icon={Apartment} label={`Данные: ${SCOPE_LABELS[scope]}`}
            count={undefined} active={filterTypeId === PROFILE} profile
            onClick={() => setFilterTypeId(PROFILE)} />
        )}
        <TypeNavItem icon={Layers} label="Все записи" count={normalEntries.filter(isLive).length}
          active={!filterTypeId} onClick={() => setFilterTypeId('')} />
        {scope === 'System' && <TypeNavItem icon={Database} label="Номенклатура"
          count={normalEntries.filter(e => isLive(e) && nomenclatureTypes.has(e.compositeTypeId)).length}
          active={filterTypeId === NOMENCLATURE_DIRECTORY} onClick={() => setFilterTypeId(NOMENCLATURE_DIRECTORY)} />}
        {showEmptyWorkTypes && <TypeNavItem icon={Database} label={workTypeRoot.name} count={liveWorkTypeCount}
          active={filterTypeId === workTypeRoot.id} onClick={() => setFilterTypeId(workTypeRoot.id)} />}
        {railGroups.filter(({ type }) => scope !== 'System' || type.id !== nomenclature.data?.rootTypeId).map(({ type: t, items }) => (
          <TypeNavItem key={t.id}
            icon={isDocType(t.id) ? Description : Database}
            label={t.name} count={t.id === workTypeRoot?.id ? liveWorkTypeCount : items.filter(isLive).length} doc={isDocType(t.id)}
            active={filterTypeId === t.id} onClick={() => setFilterTypeId(t.id)} />
        ))}
        {!system && rail.noType.length > 0 && !tq && (
          <TypeNavItem label="Без типа" count={rail.noType.filter(isLive).length} muted
            active={filterTypeId === NO_TYPE} onClick={() => setFilterTypeId(NO_TYPE)} />
        )}
      </aside>}

      {/* Панель хранит состояние редакторов групп и назначений, чьи диалоги открываются через портал. */}
      <div hidden={projectionUnavailable} className="flex-1 min-w-0">
        {filterTypeId === PROFILE && profileType ? (
          <ProfileDetail scope={scope} type={profileType} object={profileObject} templateKey={profileKey!}
            onEdit={() => profileObject && setEditEntry(profileObject)} />
        ) : (
        <>
        <div className="flex flex-wrap items-center gap-3 mb-4">
          <div className="min-w-40 flex-1 max-w-sm">
            <SearchInput value={search} onChange={setSearch}
              placeholder={groupDirectory ? 'Поиск групп' : selectedType ? `Поиск: ${selectedType.name}…` : 'Поиск по каталогу…'} />
          </div>
          {batch.picked ? batch.bar(filtered.map(e => e.id)) : (
            <>
              <span className="ml-auto" />
              {groupDirectory && !!system?.trees.length && <CatalogGroupTreeFilter trees={system.trees}
                tree={groupTree} onChange={value => setParameter('tree', value)} />}
              {workTypeDirectory && <WorkTypeGroupFilter branch={branch}
                initialOpen={searchParams.has('treePanel')}
                sheetAvailable={!projectionUnavailable}
                onPick={system ? value => setParameter('branch', value) : setWorkBranch}
                canEdit={scope === 'System' && can.permission(recordWritePermission(WORK_TYPE_CODE))} />}
              {isNomenclature && <NomenclatureGroupSheet branch={nomenclatureBranch} onPick={setNomenclatureBranch}
                initialOpen={searchParams.has('treePanel')}
                sheetAvailable={!projectionUnavailable}
                canEdit={can.permission('core.nomenclature.edit')} />}
              {addControl}
            </>
          )}
        </div>
        {!projectionUnavailable && <>
        {isNomenclature && nomenclature.data?.status === 'role-unavailable' &&
          <p role="status" className="mb-3 text-body-medium text-on-surface-variant">Роль справочника номенклатуры не обеспечена.</p>}

        {/* Ссылка вела на запись, которой здесь нет, — сказать, а не молча показать список. */}
        {linkedId && !isLoading && !linked && (
          <p className="mb-3 text-body-small text-warning">
            Записи из ссылки на этом уровне нет: её могли удалить.{' '}
            <button type="button" className="underline" onClick={unlink}>Скрыть</button>
          </p>
        )}

        {isLoading ? (
          <div className="text-center py-12 text-on-surface-variant text-body-medium">Загрузка...</div>
        ) : isNomenclature && nomenclature.isPending ? (
          <p role="status" className="text-body-medium">Загрузка номенклатуры…</p>
        ) : isNomenclature && nomenclature.isError ? (
          <p role="alert" className="text-body-medium text-error">{apiError(nomenclature.error, 'Не удалось прочитать номенклатуру')}</p>
        ) : activeNomenclatureBranch && nomenclatureRows.isPending ? (
          <p role="status" className="text-body-medium">Загрузка ветки…</p>
        ) : activeNomenclatureBranch && nomenclatureRows.isError ? (
          <div className="space-y-2">
            <p role="alert" className="text-body-medium text-error">{apiError(nomenclatureRows.error, 'Ветка не прочиталась')}</p>
            <Button variant="outlined" loading={nomenclatureRows.isFetching}
              onClick={() => void nomenclatureRows.refetch()}>Повторить чтение ветки</Button>
          </div>
        ) : branch && branchRows.isError ? (
          <p role="alert" className="text-body-medium text-error">{apiError(branchRows.error, 'Ветка не прочиталась')}</p>
        ) : branch && branchRows.isPending ? (
          <p role="status" className="text-body-medium">Читаем ветку…</p>
        ) : entries.length === 0 ? (
          <EmptyState icon={<Icon icon={Database} size={40} />} title="Каталог пуст"
            description={mayAdd || canCreateGroup ? 'Добавьте справочные данные этого уровня.' : 'В справочнике пока нет позиций.'}
            action={addControl} />
        ) : filtered.length === 0 ? (
          <div className="text-center py-10 text-on-surface-variant text-body-medium">Ничего не найдено</div>
        ) : filterTypeId ? (
          // Выбран один тип — плоский список без аккордеона (тип уже виден в рейле).
          <div className="border border-outline-variant rounded-lg overflow-hidden">
            <div className="flex items-center gap-2 px-4 py-3 bg-surface border-b border-outline-variant">
              <span className="flex-1 text-body-medium font-medium text-on-surface-variant">
                {filterTypeId === NOMENCLATURE_DIRECTORY ? 'Номенклатура'
                  : selectedType?.name ?? (workTypeDirectory ? 'Вид работ' : 'Без типа')}
              </span>
              {selectedType && isDocType(selectedType.id) && (
                <StatusText>внеш. документ</StatusText>
              )}
              <span className="text-body-small text-on-surface-variant">{filtered.filter(isLive).length}</span>
              {batch.menu}
            </div>
            {workTypeDirectory && !batch.picked ? (
              <WorkTypeGroupTable entries={filtered} scope={scope} scopeId={scopeId} inspectedId={inspected?.id}
                onInspect={entry => setInspectedId(entry.id)} forceArchiveOpen={searching} resolvePool={scopeChain}
                onOpenProxy={setEditEntry} canDelete={canDelete} onDelete={setDeleteTarget} deleteDisabled={deletePending}
                archiveAction={archiveAction} archiveDisabled={archive.pending} />
            ) : <div>{groupDirectory ? groupRows(filtered) : rows(filtered)}</div>}
          </div>
        ) : (
          // «Все записи» — группы-аккордеоны по типу.
          <div className="space-y-2">
            {groups.map(({ type: t, items }) => {
              const isOpen = searching || expandedTypes.has(t.id);
              return (
                <div key={t.id} className="border border-outline-variant rounded-lg overflow-hidden">
                  <button type="button" onClick={() => toggleType(t.id)} aria-expanded={isOpen}
                    className="w-full flex items-center gap-2 px-4 py-3 bg-surface state-layer text-left">
                    {isOpen ? <Icon icon={KeyboardArrowUp} size={18} className="text-on-surface-variant shrink-0" /> : <Icon icon={KeyboardArrowDown} size={18} className="text-on-surface-variant shrink-0" />}
                    <span className="flex-1 text-body-medium font-medium text-on-surface-variant">{t.name}</span>
                    {isDocType(t.id) && (
                      <StatusText>внеш. документ</StatusText>
                    )}
                    <span className="text-body-small text-on-surface-variant font-mono">{t.code}</span>
                    <span className="text-body-small text-on-surface-variant ml-1">{items.filter(isLive).length}</span>
                  </button>
                  {isOpen && <div className="border-t border-outline-variant">{system && t.id === CLASSIFICATION_GROUP_TYPE_ID ? groupRows(items) : rows(items)}</div>}
                </div>
              );
            })}
            {noType.length > 0 && (() => {
              const isOpen = searching || expandedTypes.has(NO_TYPE);
              return (
                <div className="border border-outline-variant rounded-lg overflow-hidden">
                  <button type="button" onClick={() => toggleType(NO_TYPE)} aria-expanded={isOpen}
                    className="w-full flex items-center gap-2 px-4 py-3 bg-surface state-layer text-left">
                    {isOpen ? <Icon icon={KeyboardArrowUp} size={18} className="text-on-surface-variant shrink-0" /> : <Icon icon={KeyboardArrowDown} size={18} className="text-on-surface-variant shrink-0" />}
                    <span className="flex-1 text-body-medium font-medium text-on-surface-variant italic">Без типа</span>
                    <span className="text-body-small text-on-surface-variant">{noType.filter(isLive).length}</span>
                  </button>
                  {isOpen && <div className="border-t border-outline-variant">{rows(noType)}</div>}
                </div>
              );
            })()}
          </div>
        )}
        </>}
        {inspected && <Card className="mt-3 space-y-3">
          <div className="flex items-center justify-between gap-3">
            <h2 className="text-title-medium">{inspected.displayName}</h2>
            <Button variant="outlined" onClick={() => setEditEntry(inspected)}>Открыть запись</Button>
          </div>
          <WorkTypeMemberships key={inspected.id} id={inspected.id} name={inspected.displayName}
            canEdit={!inspected.archived && (system ? can.permission(recordWritePermission(WORK_TYPE_CODE)) : canEdit(inspected))} />
        </Card>}
        </>
        )}
      </div>

      {!projectionUnavailable && groupLinked && <div className="min-w-0 @2xl/catalog:col-start-2 @4xl/catalog:col-start-3 @4xl/catalog:row-start-1 @4xl/catalog:w-72">
        <CatalogGroupCard entry={groupLinked} group={groupsById.get(groupLinked.id)} workTypeId={workTypeRootId}
          onEdit={() => setGroupEditorEntry(groupLinked)} onClose={unlink} />
      </div>}
      {/* Отказ чтения списка не закрывает открытый редактор и не сбрасывает черновик. */}
      {groupEditorEntry !== undefined && system && (() => {
        const node = groupEditorEntry && groupsById.get(groupEditorEntry.id);
        const initial = node?.tree ?? (treeChoices.some(tree => tree.code === groupTree) ? groupTree : treeChoices[0]?.code);
        if (!initial || (groupEditorEntry && catalogEditor(node?.editEditor) !== 'group')) return null;
        const group = node && groupEditorEntry ? {
          id: node.id, name: groupEditorEntry.displayName, parentId: node.parentId,
          version: groupEditorEntry.version, path: node.path,
        } : null;
        return <CatalogClassificationGroupEditor key={group?.id ?? 'new'} group={group}
          trees={group ? system.trees : treeChoices} initialTree={initial} onClose={() => setGroupEditorEntry(undefined)} />;
      })()}
      <Modal open={addOpen} onOpenChange={setAddOpen} title="Новая запись" wide flushBody>
        {addOpen && (
          <CatalogEntryForm entry={null}
            compositeTypes={system ? compositeTypes.filter(type => system.createTypeIds.includes(type.id)) : compositeTypes}
            documentTypes={system ? documentTypes.filter(type => system.createTypeIds.includes(type.id)) : documentTypes}
            allDocTypes={allDocTypes} scope={scope} scopeId={scopeId} onClose={() => setAddOpen(false)} />
        )}
      </Modal>
      <Modal open={!!shownEntry} onOpenChange={o => { if (!o) { setEditEntry(null); unlink(); } }}
        title={shownEntry && canEdit(shownEntry) ? 'Редактировать запись' : 'Карточка записи'} wide flushBody>
        {shownEntry && system && !canEdit(shownEntry)
          ? <CatalogRecordReadView id={shownEntry.id} typeName={typesById.get(shownEntry.compositeTypeId)?.name}
            allDocTypes={allDocTypes} archiveBusy={archive.pending} onUnarchive={archiveAction(shownEntry)} />
          : shownEntry && (
          <EditEntryForm id={shownEntry.id} compositeTypes={compositeTypes} documentTypes={documentTypes}
            allDocTypes={allDocTypes} scope={scope} scopeId={scopeId} onClose={() => { setEditEntry(null); unlink(); }}
            employee={archive.isEmployee(shownEntry)} archiveBusy={archive.pending}
            onUnarchive={archiveAction(shownEntry)} />
        )}
      </Modal>
      <ConfirmDialog open={!projectionUnavailable && !!deleteTarget && canDelete(deleteTarget)} onOpenChange={o => { if (!o) setDeleteTarget(null); }}
        title={`Удалить «${deleteTarget?.displayName ?? ''}»?`} confirmLabel="Удалить"
        onConfirm={() => deleteTarget ? removeEntry(deleteTarget) : undefined}
        onRefused={e => (deleteTarget ? refusalExit(e, deleteTarget) : null)} />
      {batch.dialog}
      {!projectionUnavailable && purging && (
        <PurgeRecordDialog target={purging.target} offer={purging.offer} onClose={() => setPurging(null)} />
      )}
      {!projectionUnavailable && purgingPlanItems && (
        <WorkPlanItemPurgeDialog id={purgingPlanItems.target.id} name={purgingPlanItems.target.displayName}
          initial={purgingPlanItems.offer} onClose={() => setPurgingPlanItems(null)} />
      )}
    </div>
  );
}

/** Пункт вертикального рейла типов (issue #210, вариант B). Активный — заливка brand-subtle;
 *  документные типы (внешний каталог) — приглушённая иконка; счётчик tabular. */
/**
 * Строка рейла типов — `ListItem` ([UI-84], sharedui-md3-18). Знак красится по смыслу строки: профиль уровня —
 * `primary` (без своей заливки: выбранным его делает только `selected`), тип документа — `warning`; прочие —
 * тихие, тоном строки.
 */
function TypeNavItem({ icon, label, count, active = false, doc, muted, profile, onClick }: {
  icon?: IconDef; label: string; count?: number; active?: boolean; doc?: boolean; muted?: boolean;
  profile?: boolean; onClick: () => void;
}) {
  return (
    <ListItem onClick={onClick} selected={active} title={label}
      icon={icon} iconTone={profile ? 'text-primary' : doc ? 'text-warning' : undefined}
      headline={muted ? <span className="italic">{label}</span> : label}
      trailing={count != null ? <CountText onContainer={active && 'secondary'}>{count}</CountText> : undefined} />
  );
}
