import { useState, useMemo } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Icon } from '@/shared/ui/Icon';
import { Check, VerifiedUser } from '@/shared/ui/icons';
import { toggleInSet } from '@/shared/utils/toggleInSet';
import { Modal } from '@/shared/ui/Modal';
import { useGetDocumentSet } from '@/shared/api/documentSets';
import {
  useListQualityDocs, useListMaterialLinks, useSetMaterialLinks, useRemoveMaterialLink,
  qualityMaterialsKey, suggestLinks, useQualityMaterials,
  type LinkSuggestion, type QualityDocument, type MaterialLinkInput,
  type MaterialQualityLink,
} from '@/shared/api/qualityDocs';
import {
  SCOPE_PRIORITY, type DocumentInstance, type DocumentSet, type DocumentType, type CatalogScope,
} from '@/shared/api/types';
import { groupByTargetScope, needsFallbackScope, widestTargetScope, type LinkScope } from './linkTargets';
import { normalizeKey } from '@/shared/api/identityKey';
import {
  assessBulkLink, bestSuggestion, collectStrings, collidingIdentities, docHaystackStems,
  type BulkLinkAssessment,
} from './qualityMatch';
import { QualityDocForm } from '@/features/quality-docs/QualityDocForm';
import { useSnackbar } from '@/shared/ui/Snackbar';
import { isExpired } from './qualityValidity';
import { materialLinkFor, type MaterialRow } from './materialRow';
import { LinkPickerModal } from './LinkPickerModal';
import { MaterialsTable } from './MaterialsTable';
import { SuggestionsModal } from './SuggestionsModal';
import { BulkLinkMismatchDialog } from './BulkLinkMismatchDialog';
import { BreakLinkDialog } from './BreakLinkDialog';
import { ScopeToolbar } from './ScopeToolbar';
import { BulkSelectionBar } from './BulkSelectionBar';
import { Tooltip } from '@/shared/ui/Tooltip';
import { Button } from '@/shared/ui/Button';

// ─── Вкладка «Документы качества» ───────────────────────────────────────────────
const EMPTY_MATERIALS: MaterialRow[] = [];
type MaterialRead = { documentId: string; updatedAt: string; count: number };

export function QualityLinksTab({ instance, setId, allDocTypes }: {
  instance: DocumentInstance; setId: string; allDocTypes: DocumentType[];
}) {
  // Дефолт — КОМПЛЕКТ (issue #587). Раньше стояла System, и привязка незаметно становилась
  // общесистемной: все 113 связей комплекта 250701.ЭОМ-1 оказались на System, ни одной ниже.
  // Узкая область — обратимая ошибка (не нашлась связка), широкая — тихая (чужой сертификат
  // подставился в чужой документ).
  const [scope, setScope] = useState<CatalogScope>('Set');
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [pickerRows, setPickerRows] = useState<MaterialRow[]>([]);
  /**
   * Строка, для которой пикер открыт «в одиночку» (issue #680).
   *
   * Отдельно от `selected` намеренно: если подмешивать одиночную строку в общий выбор, закрытие
   * окна по Esc оставит её отмеченной — фантомный выбор и счётчик на нижней кнопке, которых человек
   * не заводил.
   */
  const [singleTarget, setSingleTarget] = useState<MaterialRow | null>(null);
  // Сводка перед массовой привязкой (issue #552) — показывается, только если что-то не сходится.
  const [pendingLink, setPendingLink] = useState<{
    docId: string; docName: string; chosen: MaterialRow[];
    assessment: BulkLinkAssessment<MaterialRow>;
  } | null>(null);
  const [suggestions, setSuggestions] = useState<{ items: LinkSuggestion[]; revision?: MaterialRead } | null>(null);
  const [suggestSel, setSuggestSel] = useState<Set<string>>(new Set());
  const [suggesting, setSuggesting] = useState(false);
  const [viewDoc, setViewDoc] = useState<QualityDocument | null>(null);
  // Разрыв связи — через подтверждение (issue #682): в проекте это общее правило для удаления, и
  // соседний экран контроля связок его уже соблюдает. Метку несём отдельно: у связки она бывает
  // пустой (до #554), а в строке имя материала под рукой.
  const [breaking, setBreaking] = useState<{ link: MaterialQualityLink; label: string; row: MaterialRow } | null>(null);

  const queryClient = useQueryClient();
  const { data: materials = EMPTY_MATERIALS, isFetching, isError, isSuccess, refetch } =
    useQualityMaterials(instance.id, instance.updatedAt, true);
  // Цепочка уровней комплекта (issue #587): раздел и стройка нужны и чтобы ЗАВЕСТИ связку выше
  // комплекта, и чтобы УВИДЕТЬ заведённую там — резолвер их учитывает с самого начала.
  const { data: set } = useGetDocumentSet(setId);
  const sectionId = set?.sectionId ?? null;
  const constructionId = set?.constructionId ?? null;
  /** Уровень готов принимать связки: System живёт без id, остальным id обязателен. */
  const scopeReady = scope === 'System' || !!(scope === 'Set' ? setId : scope === 'Section' ? sectionId : constructionId);
  /**
   * Область ещё не готова принимать связки (комплект догружается) — говорим об этом.
   *
   * Молчаливый выход отсюда был бы хуже отказа: пользователь нажал «Привязать», ничего не
   * произошло, и объяснить это нечем — а окно осталось открытым с выбором, как будто всё идёт.
   */
  function scopeNotReady(): boolean {
    if (scopeReady) return false;
    linksToast.error('Область связи ещё не готова — комплект загружается. Повторите через мгновение.');
    return true;
  }
  const scopeId = scope === 'Set' ? setId
    : scope === 'Section' ? sectionId
    : scope === 'Construction' ? constructionId
    : null;

  const { data: linksSystem = [] } = useListMaterialLinks({ scope: 'System' });
  // enabled по наличию id: запрос уровня без scopeId вернул бы связки ВСЕХ разделов/строек.
  const { data: linksConstruction = [] } = useListMaterialLinks(
    { scope: 'Construction', scopeId: constructionId ?? undefined, enabled: !!constructionId });
  const { data: linksSection = [] } = useListMaterialLinks(
    { scope: 'Section', scopeId: sectionId ?? undefined, enabled: !!sectionId });
  const { data: linksSet = [] } = useListMaterialLinks({ scope: 'Set', scopeId: setId });
  const { data: docsSystem = [] } = useListQualityDocs({ scope: 'System' });
  const { data: docsConstruction = [] } = useListQualityDocs(
    { scope: 'Construction', scopeId: constructionId ?? undefined, enabled: !!constructionId });
  const { data: docsSection = [] } = useListQualityDocs(
    { scope: 'Section', scopeId: sectionId ?? undefined, enabled: !!sectionId });
  const { data: docsSet = [] } = useListQualityDocs({ scope: 'Set', scopeId: setId });
  const linksToast = useSnackbar();
  const setLinks = useSetMaterialLinks();
  const removeLink = useRemoveMaterialLink();

  const docById = useMemo(() => {
    const m = new Map<string, QualityDocument>();
    // Порядок = приоритет: узкий уровень раньше широкого, первый победивший остаётся.
    [...docsSet, ...docsSection, ...docsConstruction, ...docsSystem]
      .forEach(d => { if (!m.has(d.id)) m.set(d.id, d); });
    return m;
  }, [docsSystem, docsConstruction, docsSection, docsSet]);
  const docName = useMemo(() => {
    const m = new Map<string, string>();
    docById.forEach((d, id) => m.set(id, d.displayName));
    return m;
  }, [docById]);

  /** Все связки всех четырёх уровней — один материал может нести не одну (см. shadowedBy). */
  const allLinks = useMemo(
    () => [...linksSystem, ...linksConstruction, ...linksSection, ...linksSet],
    [linksSystem, linksConstruction, linksSection, linksSet]);

  /**
   * Связка, которая вступит в силу, если снять эту, — или null.
   *
   * `linkByKey` держит только победившую, поэтому по экрану не видно, что под ней лежит другая. Без
   * этого подтверждение разрыва обещало бы «материал останется без документа качества», а в PDF
   * подставился бы документ с уровня пошире — и человек, который снимал связь именно чтобы её
   * убрать, узнал бы об этом из готового PDF.
   */
  const shadowedBy = (link: MaterialQualityLink): MaterialQualityLink | null => {
    if (!breaking) return null;
    return materialLinkFor(breaking.row, key => allLinks
      .filter(candidate => candidate.materialKey === key && candidate.id !== link.id)
      .sort((a, b) => SCOPE_PRIORITY[a.scope] - SCOPE_PRIORITY[b.scope])[0]) ?? null;
  };

  const linkByKey = useMemo(() => {
    // Связка кладётся ЦЕЛИКОМ, а не парой id: её область нужна и для записи (перепривязка идёт в
    // область действующей связки, issue #681), и для предупреждения о том, куда достаёт разрыв.
    const m = new Map<string, MaterialQualityLink>();
    // Узкий уровень побеждает широкий — тот же приоритет, что у QualityLinkResolver на генерации
    // (Set=1 … System=5). Здесь это порядок перезаписи: последний записавший и остаётся.
    [...linksSystem, ...linksConstruction, ...linksSection, ...linksSet]
      .forEach(l => m.set(l.materialKey, l));
    return m;
  }, [linksSystem, linksConstruction, linksSection, linksSet]);

  // Строки, спорящие за одну связку (issue #585): совпало значение идентичности, но не ключ целиком.
  const colliding = useMemo(() => collidingIdentities(materials, normalizeKey), [materials]);

  // Связь ищем по СОСТАВНОМУ ключу материала — у него ровно один ключ (#582). Прежний перебор «любое
  // поле идентичности» позволял двум связкам претендовать на один материал: на живых данных из 151
  // строки реестра у 49 нашлась связка и по артикулу, и по наименованию, и во всех 49 сертификаты
  // были разные — побеждала именная, потому что «Наименование» стоит в схеме раньше «Артикула».
  const findLink = (m: MaterialRow) => materialLinkFor(m, key => linkByKey.get(key));
  const materialsByKey = new Map(materials.map(row => [row.key, row]));
  const selectedRows = materials.filter(row => selected.has(row.key));
  const currentSelection = new Set(selectedRows.map(row => row.key));
  if (isSuccess && !isFetching) {
    // Устаревший ключ не должен вернуться в выбор при следующем перечитывании CSV.
    if (currentSelection.size !== selected.size) setSelected(currentSelection);
    // Уже открытый подбор относится ко всему исходному набору, а не к его оставшейся части.
    if (pickerRows.some(row => !materialsByKey.has(row.key))) closePicker();
    if (pendingLink?.chosen.some(row => !materialsByKey.has(row.key))) {
      setPendingLink(null);
      setSingleTarget(null);
    }
  }
  const otherBreakingRows = breaking ? materials.filter(row => row.key !== breaking.row.key
    && findLink(row)?.id === breaking.link.id) : [];
  const breaksLegacyLink = breaking !== null && [breaking.row, ...otherBreakingRows]
    .some(row => row.legacyKey === breaking.link.materialKey);

  // Авто-подсказки: лучший непросроченный документ из библиотеки (правило — в bestSuggestion, там
  // же и порог, общий с ручной проверкой: до issue #682 их было два, и совпадали они случайно).
  const libHays = useMemo(
    () => [...docById.values()].map(d => ({ doc: d, expired: isExpired(d, allDocTypes), stems: docHaystackStems(d.displayName, d.requisites) })),
    [docById, allDocTypes],
  );
  const suggestionByKey = useMemo(() => {
    const map = new Map<string, { doc: QualityDocument; score: number }>();
    const active = libHays.filter(h => !h.expired);
    if (active.length === 0) return map;
    for (const mat of materials) {
      if (findLink(mat)) continue;
      const best = bestSuggestion(mat, active);
      if (best) map.set(mat.key, best);
    }
    return map;
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [materials, libHays, linkByKey]);

  function toggle(key: string) {
    setSelected(prev => toggleInSet(prev, key));
  }

  /** Название документа + все его строковые реквизиты — «стог», с которым сравниваем материал. */
  function docHaystackText(doc: QualityDocument): string[] {
    const parts: string[] = [doc.displayName];
    collectStrings(doc.requisites as Record<string, unknown>, parts);
    return parts;
  }

  /** Область действующей связки материала — та, в которую его перепривязка и обязана писать. */
  const existingScopeOf = (m: { key: string }): LinkScope | undefined => {
    const row = materialsByKey.get(m.key);
    const l = row && findLink(row);
    return l ? { scope: l.scope, scopeId: l.scopeId ?? null } : undefined;
  };

  /**
   * Область, которую видит пикер: САМАЯ ШИРОКАЯ из тех, куда лягут связки.
   *
   * На выбор из библиотеки она не влияет (библиотека грузится целиком), а вот новый документ —
   * созданный вручную или импортированный из интернета — заводится именно в ней. Взять сюда область
   * из селектора, когда связка пишется выше, значит завести документ уже, чем связку на него: в
   * другом комплекте связка найдётся, а документ — нет, и в строке останется «(документ)» вместо
   * имени. Соседний экран решает то же самое и так же (QualityDocLinks).
   */
  const pickerScope = widestTargetScope(pickerRows, existingScopeOf, { scope, scopeId });

  function openPickerFor(m: MaterialRow) {
    setSingleTarget(m);
    setPickerRows([m]);
  }

  function openPickerForSelected() {
    setSingleTarget(null); // иначе окно откроется для строки, оставшейся от прошлого одиночного захода
    setPickerRows(selectedRows);
  }

  function closePicker() {
    setPickerRows([]);
    setSingleTarget(null);
  }

  const materialsQueryState = () =>
    queryClient.getQueryState<MaterialRow[]>([...qualityMaterialsKey, instance.id, instance.updatedAt]);

  function matchesMaterialRead(revision: MaterialRead, count: number | undefined) {
    return revision.documentId === instance.id && revision.updatedAt === instance.updatedAt && revision.count === count;
  }

  function readCurrentRows(rows: readonly MaterialLinkInput[], saved = 0, revision?: MaterialRead) {
    // Импорт из пикера может завершиться после перечитывания: проверяем текущий ответ кэша.
    const savedSet = queryClient.getQueryData<DocumentSet>(['document-sets', setId]);
    const savedVersion = savedSet?.instances?.find(doc => doc.id === instance.id)?.updatedAt ?? instance.updatedAt;
    const latest = materialsQueryState();
    const currentRows = new Map(latest?.data?.map(row => [row.key, row]));
    if (savedVersion === instance.updatedAt && rows.length > 0 && latest?.status === 'success' && latest.fetchStatus === 'idle'
      && !latest.isInvalidated && (!revision || matchesMaterialRead(revision, latest.dataUpdateCount))
      && rows.every(row => currentRows.has(row.key))) return currentRows;
    const retry = revision === undefined ? 'Обновите список и выберите материалы снова.' : 'Повторите подбор по истории.';
    linksToast.error(saved > 0
      ? `Часть связей сохранена. Материалы изменились или ещё загружаются. ${retry}`
      : `Материалы изменились или ещё загружаются. ${retry}`);
    return null;
  }

  /**
   * Выбран документ для привязки. Прежде чем связывать — СВОДКА (issue #552).
   *
   * Отсюда и родились 68 неверных связок из 69: отметить весь список материалов и ткнуть один
   * сертификат можно было без единого сигнала, а после привязки все строки выглядели одинаково
   * благополучно. Запрещать нельзя — у артикулов сравнивать нечего, и запрет ломал бы честный
   * сценарий; поэтому предупреждаем и показываем, чего именно не сходится.
   */
  async function handlePick(doc: QualityDocument) {
    const chosen = pickerRows;
    if (!readCurrentRows(chosen)) return;
    const assessment = assessBulkLink(chosen, m => m.idValues.join(' '), docHaystackText(doc));

    if (assessment.mismatched.length > 0) {
      setPickerRows([]);
      setPendingLink({ docId: doc.id, docName: doc.displayName, chosen, assessment });
      return;
    }
    await linkChosen(doc.id, chosen);
  }

  /**
   * Единственная точка записи связок (issue #681).
   *
   * Строка со связкой пишется в область ЭТОЙ связки, строка без связки — в область из селектора.
   * Одной областью на всех отправлять нельзя: команда апсертит по тройке (область, объект, ключ),
   * и запись с другой областью заводит вторую связку, оставив прежнюю действовать в других
   * комплектах. Возвращает false, если отправлять было некуда, — вызывающий тогда не закрывает
   * окно и не сбрасывает выбор.
   */
  async function linkMaterials(docId: string, rows: readonly MaterialLinkInput[], revision?: MaterialRead, progress = { saved: 0 }): Promise<boolean> {
    // Уровень выбран, а его id ещё не доехал (комплект перезагружается) — связку класть некуда:
    // с пустым scopeId она стала бы «на все разделы разом», чего в селекторе никто не выбирал.
    // Спрашиваем, только если селектор вообще участвует: перепривязке в своей области он не нужен.
    if (needsFallbackScope(rows, existingScopeOf) && scopeNotReady()) return false;
    // Метку материала кладём в связку сразу (issue #554): человеческое имя есть только здесь —
    // строки наборов данных не хранятся, и на экране контроля восстановить его будет неоткуда.
    for (const group of groupByTargetScope(rows, existingScopeOf, { scope, scopeId })) {
      // Пока предыдущая область сохранялась, CSV мог перечитаться с другими ключами.
      const currentRows = readCurrentRows(rows, progress.saved, revision);
      if (!currentRows) return false;
      await setLinks.mutateAsync({
        scope: group.scope, scopeId: group.scopeId,
        materials: group.materials.map(m => ({
          key: m.key, label: m.label, materialTypeId: currentRows.get(m.key)?.materialTypeId,
        })),
        qualityDocumentId: docId,
      });
      progress.saved += group.materials.length;
    }
    return rows.length > 0;
  }

  async function linkChosen(docId: string, chosen: MaterialRow[]) {
    if (!await linkMaterials(docId, chosen)) return;
    closePicker();
    setPendingLink(null);
    // Выбор сбрасываем только у массового пути: одиночная привязка его не заводила и трогать
    // отмеченные пользователем строки не должна.
    if (!singleTarget) setSelected(new Set());
  }

  async function handleSuggest() {
    const source = materialsQueryState();
    if (!source?.data?.length || !readCurrentRows(source.data)) return;
    const revision = { documentId: instance.id, updatedAt: instance.updatedAt, count: source.dataUpdateCount };
    setSuggesting(true);
    try {
      const s = await suggestLinks({
        setId, materials: source.data.filter(m => !findLink(m)).map(m => ({
          key: m.key, name: m.label, materialTypeId: m.materialTypeId,
        })),
      });
      // Повторное чтение может изменить назначение UUID даже при прежнем ключе и типе строки.
      if (!readCurrentRows(source.data, 0, revision)) return;
      setSuggestions({ items: s, revision });
      setSuggestSel(new Set(s.map(x => x.materialKey)));
    } catch (e) {
      // Без этого отказ (например, 403 у роли без права вести документы качества) уходил
      // необработанным: кнопка крутилась и молча не делала ничего (ревью PR #1251).
      linksToast.apiError(e, 'Не удалось подобрать связи');
    } finally { setSuggesting(false); }
  }

  // Принять предложенный документ для одной строки / для всех с подсказкой.
  async function acceptSuggestion(mat: MaterialRow, docId: string) {
    await linkMaterials(docId, [{ key: mat.key, label: mat.label }]);
  }
  /**
   * Показать подсказки из библиотеки в том же обзоре, что и подсказки по истории (issue #682).
   *
   * Раньше эта кнопка привязывала N связок одним нажатием без всякого обзора — при том что ручная
   * массовая привязка предупреждает, а модалка «Предложенные связи» рядом делает ровно этот обзор
   * для подсказок по истории. Два соседних действия с одним смыслом вели себя противоположно.
   * Подтверждающий диалог был бы здесь неверным инструментом: все предложения по построению
   * проходят порог, и диалог приучал бы жать «да».
   */
  function reviewLibrarySuggestions() {
    const list: LinkSuggestion[] = [];
    for (const mat of materials) {
      const s = suggestionByKey.get(mat.key);
      if (!s) continue;
      list.push({
        materialKey: mat.key, materialName: mat.label,
        qualityDocumentId: s.doc.id, docDisplayName: s.doc.displayName, score: s.score,
      });
    }
    setSuggestions({ items: list });
    setSuggestSel(new Set(list.map(x => x.materialKey)));
  }

  async function applySuggestions() {
    const chosen = (suggestions?.items ?? []).filter(s => suggestSel.has(s.materialKey));
    // группируем по документу — один вызов на документ (внутри разойдётся ещё и по областям)
    const byDoc = new Map<string, MaterialLinkInput[]>();
    for (const s of chosen) {
      const arr = byDoc.get(s.qualityDocumentId) ?? [];
      // у подсказки имя материала своё — оно же показывалось человеку в списке предложений
      arr.push({ key: s.materialKey, label: s.materialName });
      byDoc.set(s.qualityDocumentId, arr);
    }
    const revision = suggestions?.revision;
    const progress = { saved: 0 };
    for (const [docId, items] of byDoc) {
      if (await linkMaterials(docId, items, revision, progress)) continue;
      if (revision && !matchesMaterialRead(revision, materialsQueryState()?.dataUpdateCount))
        setSuggestions(null);
      return;
    }
    setSuggestions(null);
  }

  const linkedCount = materials.filter(m => findLink(m)).length;
  const suggestCount = suggestionByKey.size;

  /** Выбранные строки, чья связка живёт ШИРЕ выбранного в селекторе уровня, — им правка уйдёт туда. */
  const widerThanSelector = selectedRows
    .map(findLink)
    .filter((l): l is MaterialQualityLink => !!l && SCOPE_PRIORITY[l.scope] > SCOPE_PRIORITY[scope]);

  return (
    <div className="space-y-4">
      <BulkSelectionBar selected={currentSelection} setSelected={setSelected}
        openPickerForSelected={openPickerForSelected} scope={scope} widerThanSelector={widerThanSelector}>
        <ScopeToolbar isFetching={isFetching} refetch={refetch} materialsCount={materials.length}
          linkedCount={linkedCount} scope={scope} setScope={setScope}
          sectionId={sectionId} constructionId={constructionId} />
      </BulkSelectionBar>

      {materials.length === 0 ? (
        <p className="text-body-medium text-on-surface-variant text-center py-6">
          {isError
            ? 'Не удалось прочитать материалы. Нажмите «Обновить материалы», чтобы повторить.'
            : isFetching ? 'Загрузка материалов…'
              : 'Нет материалов. Настройте набор данных (кнопка «Источники» в шапке документа) и нажмите «Обновить материалы».'}
        </p>
      ) : (
        <MaterialsTable
          materials={materials} selected={currentSelection} toggle={toggle} colliding={colliding}
          findLink={findLink} suggestionByKey={suggestionByKey} scope={scope} scopeId={scopeId}
          docById={docById} docName={docName} setViewDoc={setViewDoc}
          openPickerFor={openPickerFor} setBreaking={setBreaking} acceptSuggestion={acceptSuggestion} />
      )}

      <div className="flex items-center gap-3">
        <Tooltip content="Посмотреть подсказки из библиотеки и привязать выбранные">
          <button onClick={reviewLibrarySuggestions} disabled={suggestCount === 0}
            className="flex items-center gap-2 px-4 py-2 text-body-medium bg-primary-container text-on-primary-container rounded-sm hover:bg-primary/15 disabled-container">
            <Icon icon={Check} size={18} /> Предложения из библиотеки ({suggestCount})
          </button>
        </Tooltip>
        <Button title="Предложить связи по истории привязок (для строк, где нет подсказки из библиотеки)" variant="outlined" onClick={handleSuggest} disabled={materials.length === 0} loading={suggesting}
          icon={<Icon icon={VerifiedUser} size={18} />}>
          Предложить по истории
        </Button>
      </div>

      <p className="text-body-small text-on-surface-variant">
        Связь хранится по идентичности материала и подмешивается в поле документа качества при
        генерации — переживает переимпорт набора данных. Подсказки из библиотеки — по релевантности
        (без просроченных); их можно принять по одной в строке или разобрать списком.
      </p>

      <BulkLinkMismatchDialog pendingLink={pendingLink} setPendingLink={setPendingLink}
        setSingleTarget={setSingleTarget} linkChosen={linkChosen} />

      <BreakLinkDialog breaking={breaking} setBreaking={setBreaking} shadowedBy={shadowedBy}
        otherMaterials={otherBreakingRows.map(row => row.label)} sharedLegacy={breaksLegacyLink}
        removeLink={id => removeLink.mutateAsync(id)} />

      {/* Область здесь — только про показ библиотеки и создание нового документа. Куда ляжет
          связка, решает linkMaterials: у строки со связкой это область ЕЁ связки (issue #681). */}
      <LinkPickerModal open={pickerRows.length > 0} onClose={closePicker} allDocTypes={allDocTypes}
        scope={pickerScope.scope} scopeId={pickerScope.scopeId} materials={pickerRows} onPick={handlePick} />

      <Modal open={viewDoc !== null} onOpenChange={o => { if (!o) setViewDoc(null); }} title="Документ качества" wide>
        {viewDoc && (
          <QualityDocForm allDocTypes={allDocTypes} scope={viewDoc.scope} scopeId={viewDoc.scopeId ?? null}
            initial={viewDoc} onSaved={() => setViewDoc(null)} />
        )}
      </Modal>

      <SuggestionsModal suggestions={suggestions?.items ?? null} setSuggestions={() => setSuggestions(null)}
        suggestSel={suggestSel} setSuggestSel={setSuggestSel}
        applySuggestions={applySuggestions} applying={setLinks.isPending} />
    </div>
  );
}
