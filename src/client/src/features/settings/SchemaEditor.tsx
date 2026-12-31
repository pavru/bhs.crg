/**
 * Редактор схемы полей — самая большая часть страницы типов (458 строк из 1419).
 *
 * Выделено из `DocumentTypesPage.tsx` (issue #1031). `normalizeGroupMembership` приехал вместе с ним
 * и остался приватным: его зовёт только этот редактор, а вынос наружу нарушил бы
 * `react-refresh/only-export-components`.
 */
import { useState, useMemo, useRef } from 'react';
import { apiError } from '@/shared/utils/apiError';
import { Icon } from '@/shared/ui/Icon';
import { Code, DataObject, Help, Memory, Refresh, Warning } from '@/shared/ui/icons';
import { Markdown } from '@/shared/ui/Markdown';
import { Button } from '@/shared/ui/Button';
import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { useUpdateDocumentTypeSchema, useMigrateFieldKey, useIdentityImpact, type FieldKeyRename, type IdentityImpact } from '@/shared/api/documentTypes';
import { ruCount } from '@/shared/utils/pluralize';
import { useListPrimitiveTypes } from '@/shared/api/primitiveTypes';
import { useListEnumTypes } from '@/shared/api/enumTypes';
import type { DocumentType } from '@/shared/api/types';
import { chainFieldKeys, parseSchemaFields, partTagCodes, resolveEffectiveFields, typeHasTag, type SchemaField, type SchemaDefinition, type FieldGroup, type TypstRender } from '@/shared/api/schema';
import { danglingKeyRefs, danglingRefPlaces } from './schemaKeyChecks';
import { TypstRendersEditor } from './TypstRendersEditor';
import { TypstBlocksPanel } from './TypstBlocksCheck';
import { useTypstBlocksCheck, blocksCheckProblemsByFn } from './useTypstBlocksCheck';
import { schemaToJson, validateFields } from './schemaConstants';
import { useTagRegistry, typeTags as typeTagDefs, unknownTagCodes, hasTag, tagCode, roleCodes, FUNCTIONAL_TAG } from '@/shared/api/tags';
import { GroupedFieldsEditor } from './GroupedFieldsEditor';
import { JsonPreview } from './FieldBuilder';
import type { FieldRegistries } from './fieldTypeOptions';
import { SectionCard } from './typeEditorShell';
import { useRegisterEditor } from './typeEditorRegistry';
import { useSnackbar } from '@/shared/ui/Snackbar';
import { InheritedFieldsPanel } from './InheritedFieldsPanel';
import { Chip } from '@/shared/ui/Chip';
import { StatusText } from '@/shared/ui/StatusText';
import { Card } from '@/shared/ui/Card';
import { TextAreaField } from '@/shared/ui/TextAreaField';
import { EditFieldTitleDialog } from './EditFieldTitleDialog';
import { serializeSchemaWithFieldJson, unchangedLocalProtectedFields, withProtectedSchemaEdits } from './protectedSchemaEdits';

/** Единственное членство (issue #197 Фаза C): каждый ключ поля остаётся только в первой группе,
 *  где встречается. Легаси-схемы могли класть поле в несколько групп — нормализуем при загрузке. */
function normalizeGroupMembership(gs: FieldGroup[]): FieldGroup[] {
  const seen = new Set<string>();
  return gs.map(g => ({
    ...g,
    fieldKeys: g.fieldKeys.filter(k => (seen.has(k) ? false : (seen.add(k), true))),
  }));
}

// ─── Schema editor (inline) ────────────────────────────────────────────────────

export function SchemaEditor({ docType, allDocTypes, onSelectType }: {
  docType: DocumentType;
  allDocTypes: DocumentType[];
  onSelectType: (id: string) => void;
}) {
  const { data: primitiveTypes = [] } = useListPrimitiveTypes();
  const { data: enumTypes = [] } = useListEnumTypes();
  const schemaDef = docType.schema as unknown as SchemaDefinition;
  const actions = docType.definitionActions;
  const canEditSchema = actions?.editSchema === true;
  const canEditPrint = actions?.editPrint === true;
  const canEditTitles = actions?.editFieldTitles === true;
  const [titleField, setTitleField] = useState<SchemaField>();
  const [titles, setTitles] = useState<ReadonlyMap<string, string>>(() => new Map());
  const [printChanged, setPrintChanged] = useState(false);
  const [fields, setFields] = useState<SchemaField[]>(() => parseSchemaFields(docType.schema));
  // Ключи полей из СОХРАНЁННОЙ схемы (issue #355): их ключи заморожены (переименование не меняет ключ).
  // Новое поле (ключа нет в наборе) — ключ авто-следует за именем. Пересчитывается при сохранении/сбросе.
  const persistedFields = useMemo(() => parseSchemaFields(docType.schema), [docType.schema]);
  const persistedKeys = useMemo(() => new Set(persistedFields.map(field => field.key)), [persistedFields]);
  const persistedRequiredKeys = useMemo(() => new Set(persistedFields.filter(field => field.required).map(field => field.key)), [persistedFields]);
  const [groups, setGroups] = useState<FieldGroup[]>(() => normalizeGroupMembership(schemaDef.groups ?? []));
  const [excludedFields, setExcludedFields] = useState<string[]>(() => schemaDef.excludedFields ?? []);
  const [fieldOverrides, setFieldOverrides] = useState<Record<string, { required?: boolean; defaultValue?: unknown }>>(
    () => schemaDef.fieldOverrides ?? {},
  );
  const [typstRenders, setTypstRenders] = useState<TypstRender[]>(() => schemaDef.typstRenders ?? []);
  const blocksCheck = useTypstBlocksCheck(docType.id, onSelectType);
  const [docTypeTags, setDocTypeTags] = useState<string[]>(() => schemaDef.tags ?? []);
  const [ungroupedOrder, setUngroupedOrder] = useState<string[]>(() => schemaDef.ungroupedOrder ?? []);
  const [help, setHelp] = useState<string>(() => schemaDef.help ?? '');
  const [showHelp, setShowHelp] = useState(false);
  const [helpPreview, setHelpPreview] = useState(false);
  const { data: tagRegistry } = useTagRegistry();
  const applicableTypeTags = typeTagDefs(tagRegistry, docType.kind);
  // Тэги вне реестра этого экземпляра — их не предлагают, но и не прячут (issue #959).
  const unknownTypeTags = unknownTagCodes(docTypeTags, tagRegistry);
  const [showJson, setShowJson] = useState(false);
  const [showTypstRenders, setShowTypstRenders] = useState(typstRenders.length > 0);
  const [showTypeTags, setShowTypeTags] = useState(false);
  const [error, setError] = useState('');
  const [dirty, setDirty] = useState(false);
  const mutation = useUpdateDocumentTypeSchema();
  // Миграция ключа (issue #357): накапливаем переименования ключей сохранённых полей (origKey→newKey),
  // после успешного сохранения схемы предлагаем перенести данные документов старый→новый.
  const renamesRef = useRef<Map<string, string>>(new Map());
  const migrateKey = useMigrateFieldKey(docType.id);
  const schemaToast = useSnackbar();
  const [pendingMigration, setPendingMigration] = useState<FieldKeyRename[] | null>(null);
  // Гейт правки полей-идентификаторов (issue #584): держим решение пользователя как промис, потому
  // что спрашивать надо ВНУТРИ save() — до записи схемы, а не после, когда связки уже осиротели.
  const identityImpact = useIdentityImpact();
  const [identityGate, setIdentityGate] = useState<
    { impact: IdentityImpact; decide: (proceed: boolean) => void } | null>(null);

  const compositeTypes = allDocTypes.filter(dt => dt.kind === 'Composite');
  const parentType = docType.parentId ? allDocTypes.find(dt => dt.id === docType.parentId) ?? null : null;
  const parentEffectiveFields = parentType ? resolveEffectiveFields(parentType, allDocTypes) : [];
  const inheritedKeys = new Set(parentEffectiveFields.map(f => f.key));
  // Ссылки на несуществующие поля (issue #639). Сверяем со ВСЕМИ ключами цепочки наследования ДО
  // исключений, а не с эффективными полями родителя: исключение ссылается на поле, которое
  // существует, — в этом его смысл, и по эффективному набору собственное исключение потомка
  // выглядело бы висячим (см. chainFieldKeys).
  const chainKeys = parentType ? chainFieldKeys(parentType, allDocTypes) : [];
  const danglingRefs = danglingKeyRefs(
    { groups, excludedFields, ungroupedOrder, fieldOverrideKeys: Object.keys(fieldOverrides) },
    [...chainKeys, ...fields.map(f => f.key)]);
  const canDropExclusions = docType.editLevel === 'Open';
  const removableRefs = danglingRefs.filter(r =>
    r.groups.length > 0 || r.ordered || r.overridden || (canDropExclusions && r.excluded));
  const dropDanglingRefs = () => {
    const dead = new Set(removableRefs.map(r => r.key));
    setGroups(gs => gs.map(g => ({ ...g, fieldKeys: g.fieldKeys.filter(k => !dead.has(k)) })));
    if (canDropExclusions) setExcludedFields(ks => ks.filter(k => !dead.has(k)));
    setUngroupedOrder(ks => ks.filter(k => !dead.has(k)));
    setFieldOverrides(o => Object.fromEntries(Object.entries(o).filter(([k]) => !dead.has(k))));
    setDirty(true);
  };
  const effectiveFields = resolveEffectiveFields(docType, allDocTypes);
  // Роли считаются по ЧЕРНОВИКУ тэгов типа: поставили тэг справочника — тэги его полей предлагаются
  // сразу, до сохранения. У предков — по сохранённому: их черновика здесь нет.
  const roles = roleCodes(tagRegistry).filter(code =>
    hasTag(docTypeTags, code) || (!!parentType && typeHasTag(parentType, code, allDocTypes)));
  // Части составного поля справочника (issue #1473): «Сокращённое» в «Наименовании» организации.
  const partTags = partTagCodes(docType, allDocTypes, tagRegistry);
  const reg: FieldRegistries = { owner: docType.module, compositeTypes, primitiveTypes, enumTypes, allDocTypes, tagRegistry, roles, partTags };
  // Унаследованные поля для группировки — активные (исключённые не показываем в раскладке).
  const activeInheritedFields = parentEffectiveFields.filter(f => !excludedFields.includes(f.key));

  const handleExclude = (key: string) => {
    setExcludedFields(prev => [...prev.filter(k => k !== key), key]);
    setFieldOverrides(prev => { const n = { ...prev }; delete n[key]; return n; });
    setDirty(true);
  };
  const handleInclude = (key: string) => { setExcludedFields(prev => prev.filter(k => k !== key)); setDirty(true); };
  const handleOverrideRequired = (key: string, required: boolean) => {
    setFieldOverrides(prev => ({ ...prev, [key]: { ...prev[key], required } })); setDirty(true);
  };
  const handleOverrideDefaultValue = (key: string, value: unknown) => {
    setFieldOverrides(prev => {
      const cur = prev[key] ?? {};
      if (value === undefined) {
        const { defaultValue: _, ...rest } = cur as { required?: boolean; defaultValue?: unknown };
        return Object.keys(rest).length ? { ...prev, [key]: rest } : { ...prev, [key]: rest };
      }
      return { ...prev, [key]: { ...cur, defaultValue: value } };
    }); setDirty(true);
  };
  const handleResetOverride = (key: string) => {
    setFieldOverrides(prev => { const n = { ...prev }; delete n[key]; return n; }); setDirty(true);
  };

  // Сохранение схемы: бросает при ошибке валидации/мутации — чтобы общий «Сохранить»/гард
  // прерывались, а ошибка показывалась здесь же (issue #197 Фаза C).
  async function save() {
    if (!dirty) return;
    if (!canEditSchema && !canEditTitles && !canEditPrint) throw new Error('Настройка типа недоступна');
    setError('');
    const protectedKeys = new Set(docType.protectedInheritedFieldKeys);
    const keptFields = unchangedLocalProtectedFields(
      fields, persistedFields, schemaDef.fields, protectedKeys, docType.protectedLocalFieldJson,
    );
    const fieldError = canEditSchema ? validateFields(fields, field => keptFields.has(field)) : undefined;
    if (fieldError) { setError(fieldError); throw new Error(fieldError); }
    const conflict = canEditSchema ? fields.find(f => !keptFields.has(f)
      && (inheritedKeys.has(f.key.trim()) || protectedKeys.has(f.key.trim()))) : undefined;
    if (conflict) { const m = `Ключ "${conflict.key}" уже есть в родительском типе`; setError(m); throw new Error(m); }

    // Имена Typst-блоков уникальны В ПРЕДЕЛАХ ТИПА (issue #773): каждый тип — свой модуль со своей
    // областью, и `Адрес.full` рядом с `Подписант.full` совершенно законны. Прежняя проверка на
    // уникальность по всей системе осталась бы прямым запретом на результат миграции — она сама
    // срезает префиксы и порождает такие совпадения, после чего схему было бы не сохранить.
    const definedFnNames = typstRenders.map(r => r.fnName.trim()).filter(Boolean);
    const localDup = definedFnNames.find((n, i) => definedFnNames.indexOf(n) !== i);
    if (localDup) { const m = `Имя функции "${localDup}" задано дважды в этом типе`; setError(m); throw new Error(m); }

    const schemaJson = canEditSchema
      ? schemaToJson(fields.map(field => keptFields.get(field) ?? field), excludedFields, fieldOverrides,
        groups, typstRenders, docTypeTags, ungroupedOrder, help)
      : serializeSchemaWithFieldJson(withProtectedSchemaEdits(
        docType.schema, canEditTitles ? titles : new Map(), canEditPrint && printChanged ? typstRenders : undefined,
        docType.protectedLocalFieldJson,
      ));
    const renames = [...renamesRef.current]
      .filter(([from, to]) => from !== to && persistedKeys.has(from) && fields.some(field => field.key === to))
      .map(([oldKey, newKey]) => ({ oldKey, newKey }));

    // Правка полей-идентификаторов осиротит связки «материал → документ качества» (issue #584):
    // ключ составной, и добавление поля, снятие тэга или перенумерация меняют ключи ВСЕХ материалов
    // разом. Молча этого делать нельзя — документ выпустился бы без сертификатов при здоровом виде
    // в UI. Отказ сервера считать последствия сохранение не блокирует: предупреждение — не гейт
    // целостности, а помощь, и ронять из-за него правку схемы неправильно.
    try {
      const impact = canEditSchema ? await identityImpact.mutateAsync({ id: docType.id, schema: schemaJson }) : null;
      if (impact?.changed && impact.affectedLinks > 0) {
        const proceed = await new Promise<boolean>(decide => setIdentityGate({ impact, decide }));
        if (!proceed) {
          const m = 'Сохранение отменено: правка полей-идентификаторов не подтверждена';
          setError(m); throw new Error(m);
        }
      }
    } catch (err: unknown) {
      if (err instanceof Error && err.message.startsWith('Сохранение отменено')) throw err;
    }

    try {
      await mutation.mutateAsync({ id: docType.id, schema: schemaJson, fieldKeyRenames: renames.length ? renames : undefined });
      setTitles(new Map()); setPrintChanged(false); setDirty(false);
      // Проверка сборки блоков после сохранения (issue #309, фаза 2) — не блокирует save.
      if (typstRenders.length > 0) void blocksCheck.run(typstRenders);
      // issue #357: после сохранения схемы предлагаем перенести значения переименованных полей.
      renamesRef.current.clear();
      if (renames.length) setPendingMigration(renames);
    } catch (err: unknown) {
      // Текст сервера, а не «Request failed with status code 409». С уровнями правки схемы
      // (issue #956) это стало решающим: отказ называет ПОЛЕ и причину — «поле модуля „Табельный
      // номер" удалено или переименовано», — а схема правится десятком изменений сразу, и без
      // имени поля откатывать нечего.
      setError(apiError(err, 'Ошибка сохранения'));
      throw err;
    }
  }
  useRegisterEditor('schema', dirty, save, () => {
    renamesRef.current.clear();
    setFields(parseSchemaFields(docType.schema));
    setGroups(normalizeGroupMembership(schemaDef.groups ?? []));
    setExcludedFields(schemaDef.excludedFields ?? []);
    setFieldOverrides(schemaDef.fieldOverrides ?? {});
    setTypstRenders(schemaDef.typstRenders ?? []);
    setDocTypeTags(schemaDef.tags ?? []);
    setUngroupedOrder(schemaDef.ungroupedOrder ?? []);
    setHelp(schemaDef.help ?? '');
    setTitles(new Map()); setPrintChanged(false); setError(''); setDirty(false);
  });

  return (
    <div className="space-y-4">
      {titleField && canEditTitles && <EditFieldTitleDialog field={titleField}
        onClose={() => setTitleField(undefined)}
        onConfirm={title => {
          setFields(current => current.map(field => field.key === titleField.key ? { ...field, title } : field));
          setTitles(current => new Map(current).set(titleField.key, title));
          setDirty(true);
        }} />}
      {parentType && (
        <div>
          <div className="flex items-center gap-2 mb-2">
            <p className="text-title-small text-on-surface-variant">
              Унаследовано от «{parentType.name}»
            </p>
            {excludedFields.length > 0 && (
              <span className="text-body-small text-on-surface-variant">(исключено: {excludedFields.length})</span>
            )}
          </div>
          <InheritedFieldsPanel
            parentEffectiveFields={parentEffectiveFields}
            excludedFields={excludedFields}
            fieldOverrides={fieldOverrides}
            compositeTypes={compositeTypes}
            enumTypes={enumTypes}
            allowInclusion={canEditSchema && docType.editLevel === 'Open'}
            allowOverrides={canEditSchema}
            protectedFieldKeys={docType.protectedInheritedFieldKeys}
            onExclude={handleExclude}
            onInclude={handleInclude}
            onOverrideRequired={handleOverrideRequired}
            onOverrideDefaultValue={handleOverrideDefaultValue}
            onResetOverride={handleResetOverride}
          />
        </div>
      )}

      {/* Висячие ссылки (issue #639): ключ в раскладке групп или в исключениях, которому не
          соответствует ни своё поле, ни унаследованное. В интерфейсе такой ключ не виден нигде —
          в раскладке рисуются поля, а не имена, — поэтому «ДатаДокумнета» и пережил все правки
          схемы. Чистим по кнопке и обычным «Сохранить»: молча править чужую схему нельзя. */}
      {danglingRefs.length > 0 && (
        <div className="flex items-start gap-2 rounded-sm border border-warning/50 bg-warning/10 px-3 py-2">
          <Icon icon={Warning} size={18} className="text-warning shrink-0 mt-0.5" />
          <div className="text-body-small text-on-surface-variant space-y-1 flex-1 min-w-0">
            <p>В схеме есть ссылки на поля, которых нет ни среди своих, ни среди унаследованных —
              скорее всего опечатка в ключе:</p>
            <ul className="space-y-0.5">
              {danglingRefs.map(r => (
                <li key={r.key}>
                  <span className="font-mono">{r.key}</span>
                  <span className="text-on-surface-variant"> — {danglingRefPlaces(r)}</span>
                </li>
              ))}
            </ul>
          </div>
          {canEditSchema && removableRefs.length > 0 && <button type="button" onClick={dropDanglingRefs}
            className="text-body-small px-2 py-1 rounded-xs border border-warning/60 text-on-surface-variant hover:bg-warning/20 shrink-0">
            Убрать ссылки
          </button>}
        </div>
      )}

      <div>
        <div className="flex items-center justify-between mb-2">
          <p className="text-title-small text-on-surface-variant">
            {parentType ? 'Поля и группировка' : 'Поля'}
          </p>
          {(fields.length > 0 || parentEffectiveFields.length > 0) && (
            <button type="button" onClick={() => setShowJson(v => !v)}
              className={`flex items-center gap-1.5 text-body-small px-2 py-1 rounded-xs ${
                showJson ? 'bg-on-surface text-surface-container' : 'text-on-surface-variant hover:text-on-surface state-layer'
              }`}>
              <Icon icon={DataObject} size={18} /> JSON
            </button>
          )}
        </div>
        {showJson && <JsonPreview fields={fields} groups={groups} excludedFields={excludedFields} fieldOverrides={fieldOverrides} />}
        {/* Редактор ПРЯЧЕМ, а не размонтируем (issue #527): в нём живёт состояние карточек полей —
            база сравнения ключа, снятый замок, раскрытая карточка. Заглянув в JSON посреди
            переименования, пользователь возвращался к полю, которое снова считается новым: замок
            снят молча, предупреждение о дрейфе данных пропало, перенос данных уже не предложится. */}
        <div className={showJson ? 'hidden' : undefined}>
            <GroupedFieldsEditor
              fields={fields}
              readOnly={!canEditSchema}
              extendable={docType.editLevel === 'Extendable'}
              onEditTitle={canEditTitles ? setTitleField : undefined}
              acceptanceFields={docType.acceptanceFields}
              onFieldsChange={f => { setFields(f); setDirty(true); }}
              groups={groups}
              onGroupsChange={g => { setGroups(g); setDirty(true); }}
              ungroupedOrder={ungroupedOrder}
              onUngroupedOrderChange={o => { setUngroupedOrder(o); setDirty(true); }}
              parentEffectiveFields={activeInheritedFields}
              disabledKeys={inheritedKeys}
              persistedKeys={persistedKeys}
              persistedRequiredKeys={persistedRequiredKeys}
              onKeyRename={(from, to) => renamesRef.current.set(from, to)}
              reg={reg}
            />
        </div>
      </div>

      {/* Тэги типа, которых в реестре этого экземпляра нет, — тэги выключенного модуля (#959).
          Та же строка, что у поля, и по той же причине: тип с невидимой меткой выглядит обычным,
          а ведёт себя иначе, стоит модуль включить обратно. */}
      {!showJson && unknownTypeTags.length > 0 && (
        <div className="flex flex-wrap items-center gap-1.5 px-1 pt-1">
          <span className="text-body-small text-on-surface-variant">Тэги модуля:</span>
          {unknownTypeTags.map(code => (
            <StatusText key={code} tone="quiet"
              title="Тэг модуля, выключенного на этом экземпляре. Пометка остаётся в схеме и заработает, когда модуль включат.">
              {code}
            </StatusText>
          ))}
        </div>
      )}

      {!showJson && applicableTypeTags.length > 0 && (
        <SectionCard icon={<Icon icon={Memory} size={18} />} title="Функциональные тэги типа"
          count={docTypeTags.length} countClass="text-tertiary"
          open={showTypeTags} onToggle={() => setShowTypeTags(v => !v)}>
          <div className="flex flex-wrap gap-x-1.5 gap-y-2 pt-2">
            {applicableTypeTags.map(t => {
              const protectedTag = docType.protectedTypeTags?.includes(t.code) === true;
              const on = hasTag(docTypeTags, t.code);
              // Ограничение носителей (issue #258): тэг занят другими типами сверх лимита и текущий тип
              // его не несёт → дизейбл + тултип с занятыми типами.
              const max = t.restriction?.maxBearers ?? null;
              const otherBearers = max == null ? [] : allDocTypes.filter(dt => dt.id !== docType.id
                && hasTag((dt.schema as { tags?: string[] }).tags, t.code));
              const blocked = max != null && !on && otherBearers.length >= max;
              const title = blocked
                ? `Тэг уже назначен: ${otherBearers.map(b => `«${b.name}»`).join(', ')}. Допустимо не более ${max}.`
                : t.description;
              return (
                // Подсказка — `title` самого чипа: у неактивного она и говорит, почему нельзя (ревью #1704).
                <Chip key={t.code} selected={on} disabled={blocked || protectedTag || !canEditSchema}
                  title={protectedTag ? 'Роль системного справочника нельзя снять' : title}
                  onClick={() => { setDocTypeTags(prev => on ? prev.filter(c => tagCode(c) !== t.code) : [...prev, t.code]); setDirty(true); }}>
                  {t.label}
                </Chip>
              );
            })}
          </div>
          {(() => {
            // issue #258: если тип назначен профилем уровня — read-only заметка «где редактируется + ключ».
            const p = [
              { code: FUNCTIONAL_TAG.profileConstruction, level: 'Стройка', key: 'стройка' },
              { code: FUNCTIONAL_TAG.profileSection, level: 'Раздел', key: 'раздел' },
              { code: FUNCTIONAL_TAG.profileSet, level: 'Комплект', key: 'комплект' },
            ].find(x => docTypeTags.includes(x.code));
            return p ? (
              <p className="mt-2 text-body-small text-on-surface-variant">
                Используется как <span className="text-primary font-medium">профиль уровня «{p.level}»</span>:
                его объект редактируется в «Общие данные» уровня, поля доступны в шаблоне как{' '}
                <code className="font-mono bg-surface-container text-on-surface px-1 rounded-xs">data.уровень.{p.key}.*</code>.
              </p>
            ) : null;
          })()}
        </SectionCard>
      )}

      {!showJson && (
        <SectionCard icon={<Icon icon={Help} size={18} />} title="Справка для пользователя"
          count={help.trim() ? 1 : 0} countClass="text-primary"
          open={showHelp} onToggle={() => setShowHelp(v => !v)}>
          <div className="pt-2 space-y-2">
            <p className="text-body-small text-on-surface-variant">
              Показывается при редактировании документа этого типа (напр. что подтягивается из профиля
              уровня). Markdown: <code className="font-mono">**жирный**</code>, <code className="font-mono">*курсив*</code>, списки, <code className="font-mono">[ссылки](url)</code>.
            </p>
            <div className="flex items-center gap-3 text-body-small">
              <button type="button" onClick={() => setHelpPreview(false)}
                className={!helpPreview ? 'text-primary font-medium' : 'text-on-surface-variant hover:text-on-surface-variant'}>Текст</button>
              <button type="button" onClick={() => setHelpPreview(true)}
                className={helpPreview ? 'text-primary font-medium' : 'text-on-surface-variant hover:text-on-surface-variant'}>Предпросмотр</button>
            </div>
            {helpPreview ? (
              help.trim()
                ? <Card><Markdown>{help}</Markdown></Card>
                : <p className="text-body-small text-on-surface-variant italic px-1">Пусто — введите текст на вкладке «Текст».</p>
            ) : (
              <TextAreaField label="Текст справки" readOnly={!canEditSchema} value={help} onChange={e => { setHelp(e.target.value); setDirty(true); }} rows={5}
                placeholder="Напр.: Проект, адрес и заказчик подтягиваются из профиля стройки — заполнять здесь не нужно." />
            )}
          </div>
        </SectionCard>
      )}

      {!showJson && (docType.kind === 'Composite' || docType.kind === 'Document') && (
        <SectionCard icon={<Icon icon={Code} size={18} />} title="Typst-блоки (варианты отображения)"
          count={typstRenders.length} countClass="text-tertiary"
          open={showTypstRenders} onToggle={() => setShowTypstRenders(v => !v)}>
          <div className="pt-2 space-y-3">
            <div className="flex items-center justify-between">
              <p className="text-body-small text-on-surface-variant">Функции отображения для Typst-шаблонов.</p>
              {canEditPrint && <Button variant="text" icon={<Icon icon={Refresh} size={18} />}
                loading={blocksCheck.checking} onClick={() => void blocksCheck.run(typstRenders)}>
                Проверить блоки
              </Button>}
            </div>
            {blocksCheck.problems && (
              <TypstBlocksPanel problems={blocksCheck.problems} currentTypeId={docType.id} onSelectType={onSelectType} />
            )}
            {canEditPrint ? <TypstRendersEditor
              typeCode={docType.code}
              renders={typstRenders}
              onChange={r => { setTypstRenders(r); setPrintChanged(true); setDirty(true); }}
              onBlockCommitted={r => void blocksCheck.run(r)}
              problemsByFn={blocksCheckProblemsByFn(blocksCheck.problems, docType.id)}
              fields={effectiveFields}
              allDocTypes={allDocTypes}
            /> : <ul className="space-y-1">
              {typstRenders.map(render => <li key={render.fnName} className="text-body-medium">{render.name || render.fnName}</li>)}
            </ul>}
          </div>
        </SectionCard>
      )}

      {!showJson && error && <p className="text-body-small text-error pt-1">{error}</p>}

      {/* Гейт правки полей-идентификаторов (issue #584): показываем, во что превратится ключ и
          сколько связок перестанут находиться. Отмена диалога = отказ, поэтому решение отдаём в
          decide и в onOpenChange тоже. */}
      <ConfirmDialog
        open={!!identityGate}
        onOpenChange={o => { if (!o) { identityGate?.decide(false); setIdentityGate(null); } }}
        title="Проверьте связки документов качества"
        errorTitle="Проверьте связки документов качества"
        description={identityGate && (
          <div className="space-y-2">
            <p>
              Правка схемы может изменить подбор сертификатов. К сверке —{' '}
              <b>{ruCount(identityGate.impact.affectedLinks, 'связка', 'связки', 'связок')}</b>.
            </p>
            {!!identityGate.impact.conflictingLinks && (
              <p>Несколько связок с разными сертификатами получат одинаковый ключ.</p>
            )}
            {!!identityGate.impact.lostLinks && <p>Часть материалов может остаться без сертификата.</p>}
            {!!identityGate.impact.unverifiedLinks && (
              <p>Проверьте также материалы, которые заполняются из привязанных наборов данных.</p>
            )}
            <div className="text-body-small font-mono text-on-surface-variant space-y-0.5">
              <p>было: {identityGate.impact.before.join(' | ') || '—'}</p>
              <p>станет: {identityGate.impact.after.join(' | ') || '—'}</p>
            </div>
            <p className="text-body-small text-on-surface-variant">
              Связки можно сверить на вкладке «Документы качества» в документе.
            </p>
          </div>
        )}
        confirmLabel="Сохранить схему"
        requireCheckbox="Понимаю, что подбор сертификатов может измениться"
        onConfirm={() => { identityGate?.decide(true); setIdentityGate(null); }}
      />

      {/* Предложение миграции данных при переименовании ключа сохранённого поля (issue #357). */}
      <ConfirmDialog
        open={!!pendingMigration}
        onOpenChange={o => { if (!o) setPendingMigration(null); }}
        title="Перенести данные документов на новый ключ?"
        description={pendingMigration && (
          <div className="space-y-1">
            <p>Ключ(и) поля изменены. Перенести значения существующих документов этого типа со старого ключа на новый?</p>
            <ul className="text-body-small font-mono text-on-surface-variant">
              {pendingMigration.map(r => <li key={r.oldKey}>{r.oldKey} → {r.newKey}</li>)}
            </ul>
            {/* issue #737: ключ держат не только реквизиты — привязки наборов ссылаются на него
                своим целевым полем и ключами маппинга. Переносим вместе, иначе привязка осиротеет
                и перестанет заполнять поле молча. */}
            <p className="text-body-small text-on-surface-variant">
              Вместе с данными переедут привязки наборов данных и шаблоны привязок, нацеленные на этот ключ.
            </p>
            <p className="text-body-small text-on-surface-variant">Без переноса старые значения останутся под прежним ключом (осиротеют) — их потом покажет «Аудит».</p>
          </div>
        )}
        confirmLabel="Перенести данные"
        onConfirm={async () => {
          const renames = pendingMigration ?? [];
          setPendingMigration(null);
          let done = 0, docs = 0, bindings = 0, templates = 0;
          for (const r of renames) {
            try {
              const res = await migrateKey.mutateAsync(r);
              done++;
              docs += res.migrated; bindings += res.bindings; templates += res.templates;
            }
            catch (e) { schemaToast.error(apiError(e, `Не удалось перенести «${r.oldKey}»`)); }
          }
          if (!done) return;
          // Привязки называем только когда они были: в обычном переименовании их нет, и нулевой
          // счётчик в тосте — шум.
          const extra = [
            bindings > 0 ? `привязок: ${bindings}` : null,
            templates > 0 ? `шаблонов: ${templates}` : null,
          ].filter(Boolean).join(', ');
          schemaToast.success(`Перенесено документов: ${docs}${extra ? `; ${extra}` : ''}`);
        }}
      />
    </div>
  );
}
