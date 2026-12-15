import { useMemo, useState } from 'react';
import { Icon } from '@/shared/ui/Icon';
import { ChevronRight, KeyboardArrowDown, LinkIcon } from '@/shared/ui/icons';
import { toggleInSet } from '@/shared/utils/toggleInSet';
import type { ComputedColumn, DocumentType } from '@/shared/api/types';
import { resolveEffectiveFields, isScalarField, type SchemaField } from '@/shared/api/schema';
import { parseSourceColumnNames, parseRefMapping, buildRefMappingByName, buildRefMappingByIdentity, parseFileMapping, buildFileMapping, parseInlineMapping, buildInlineMapping } from '@/shared/api/datasetHelpers';
import { FUNCTIONAL_TAG, hasTag } from '@/shared/api/tags';
import { Select, SelectItem } from '@/shared/ui/Select';
import { Tooltip } from '@/shared/ui/Tooltip';
import { bindableFields } from '../fields/bindableFields';

/**
 * Раскладка подписи строки маппинга (issue #524). Названия полей НЕ обрезаем: в протоколах измерений
 * они различаются ХВОСТОМ — «Сопротивление изоляции L1-L2 (МОм)» против «…L2-L3…», — и обрезка по
 * ширине превращала десяток строк в неотличимые друг от друга «Сопротивление изоляции …».
 * Всплывающая подсказка не спасала: она показывает по одной строке за раз, а колонку выбирают,
 * сравнивая строки между собой.
 *
 * Только ПЕРЕНОС: ширина, размер и цвет задаются на месте. Смешивать их здесь нельзя — в Tailwind
 * побеждает не порядок классов в атрибуте, а порядок правил в стилях: `text-on-surface-variant` из общей строки
 * перебил бы локальный `text-on-surface-variant`, а `shrink-0` — локальный `flex-1` (у shorthand `flex` проигрывает
 * именно flex-shrink).
 *
 * Гибкой подписи нужен ещё и `min-w-0`: его прежде давал сам `truncate` (overflow: hidden опускает
 * min-width: auto до нуля). Без него минимум ячейки — самое длинное СЛОВО заголовка, и в узкой
 * модалке строка вылезала бы за свою рамку вместо переноса.
 */
const MAP_LABEL = 'leading-snug break-words';

/**
 * Маппинг одного составного поля (issue #374): сегмент «🔗 По ссылке | {} Встроенный». Рекурсивен —
 * в inline-режиме составные ПОД-поля получают свой такой же сегмент (сворачиваемые под-группы), что
 * даёт вложенный @@inline. Токен поля (@@ref/@@inline) — единственный вход/выход, режимы выводятся
 * из токена (+ локальный override для переключения при пустом маппинге).
 */
function CompositeFieldMapping({ field, token, onChange, columnNames, allDocTypes, depth = 0 }: {
  field: SchemaField;
  token: string | undefined;
  onChange: (token: string | undefined) => void;
  columnNames: string[];
  allDocTypes: DocumentType[];
  depth?: number;
}) {
  const inlineMap = parseInlineMapping(token);
  const refMap = parseRefMapping(token);
  const [modeOverride, setModeOverride] = useState<'ref' | 'inline' | null>(null);
  // Дефолт для пустого токена — «Встроенный» (issue #395); существующий ref-токен всё равно открывается как ref.
  const mode = modeOverride ?? (inlineMap ? 'inline' : refMap ? 'ref' : 'inline');
  const [refModeOverride, setRefModeOverride] = useState<'name' | 'identity' | null>(null);
  const refModeVal = refModeOverride ?? (refMap?.identityColumns ? 'identity' : 'name');
  const [expanded, setExpanded] = useState<Set<string>>(new Set());

  const compositeType = field.typeId ? allDocTypes.find(dt => dt.id === field.typeId) ?? null : null;
  const eff = compositeType ? resolveEffectiveFields(compositeType, allDocTypes).filter(sf => !sf.computed) : [];
  const identityFields = eff.filter(sf => isScalarField(sf) && hasTag(sf.tags, FUNCTIONAL_TAG.identity));
  const scalarSubs = eff.filter(sf => isScalarField(sf) && sf.type !== 'file');
  const compositeSubs = eff.filter(sf => sf.type === 'complex' && sf.typeId);

  const idCols = refMap?.identityColumns ?? {};
  const inlineFields = inlineMap?.fields ?? {};

  const setRefName = (col: string) => onChange(col ? buildRefMappingByName(field.typeId!, col) : undefined);
  const setRefIdentity = (idKey: string, col: string) => {
    const cols = { ...idCols }; if (col) cols[idKey] = col; else delete cols[idKey];
    onChange(Object.keys(cols).length ? buildRefMappingByIdentity(field.typeId!, cols) : undefined);
  };
  const setSub = (subKey: string, subToken: string | undefined) => {
    const fields = { ...inlineFields };
    if (subToken) fields[subKey] = subToken; else delete fields[subKey];
    onChange(Object.keys(fields).length ? buildInlineMapping(field.typeId!, fields) : undefined);
  };
  const segBtn = (m: 'ref' | 'inline', label: string) => (
    <button type="button" onClick={() => { setModeOverride(m); onChange(undefined); }}
      className={`state-layer px-2 py-0.5 ${mode === m ? 'bg-primary text-on-primary' : 'text-on-surface-variant'}`}>{label}</button>
  );

  return (
    <div className="space-y-1 rounded-sm border border-outline-variant/60 p-1.5">
      <div className="flex items-center gap-2">
        <Tooltip content={`${field.title} (${field.key}) — составное поле`}><span className={`flex-1 min-w-0 text-body-small text-on-surface-variant ${MAP_LABEL}`}>{field.title}</span></Tooltip>
        <div className="flex rounded-sm border border-outline-variant overflow-hidden text-label-small shrink-0">
          {segBtn('ref', '🔗 По ссылке')}{segBtn('inline', '{} Встроенный')}
        </div>
      </div>
      {mode === 'ref' ? (
        <>
          <div className="flex items-center gap-2">
            {refModeVal === 'name' ? (
              <Select density="dense" className="flex-1" aria-label={`Колонка с именем записи каталога для «${field.title}»`}
                value={refMap?.identityColumns ? '' : (refMap?.column ?? '')} onValueChange={setRefName} emptyItem="— не привязано —">
                {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
              </Select>
            ) : <span className="flex-1" />}
            {identityFields.length > 0 ? (
              <Select density="dense" className="w-36 shrink-0" aria-label={`Как искать запись каталога для «${field.title}»`}
                value={refModeVal} onValueChange={m => { setRefModeOverride(m as 'name' | 'identity'); onChange(undefined); }}>
                <SelectItem value="name">по имени</SelectItem><SelectItem value="identity">по идентификатору</SelectItem>
              </Select>
            ) : <Tooltip content="У типа нет полей-идентификаторов — только по имени"><span className="w-36 shrink-0 text-body-small text-on-surface-variant px-2 text-right">по имени</span></Tooltip>}
          </div>
          {refModeVal === 'identity' && (
            <div className="pl-2 space-y-1 border-l border-outline-variant">
              {identityFields.map(idf => (
                <div key={idf.key} className="flex items-center gap-2">
                  <Tooltip content={idf.key}><span className={`w-40 shrink-0 text-label-small text-on-surface-variant ${MAP_LABEL}`}>{idf.title}</span></Tooltip>
                  <Select density="dense" className="flex-1" aria-label={`Колонка для identity-поля «${idf.title}»`}
                    value={idCols[idf.key] ?? ''} onValueChange={c => setRefIdentity(idf.key, c)} emptyItem="— колонка —">
                    {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
                  </Select>
                </div>
              ))}
            </div>
          )}
          <p className="text-label-small text-on-surface-variant">Ищет существующий объект в каталоге — общие/переиспользуемые данные.</p>
        </>
      ) : (
        <>
          <div className="pl-2 space-y-1 border-l border-primary/40">
            {scalarSubs.map(sf => (
              <div key={sf.key} className="flex items-center gap-2">
                <Tooltip content={`${sf.title} (${sf.key})`}><span className={`w-40 shrink-0 text-label-small text-on-surface-variant ${MAP_LABEL}`}>{sf.title}</span></Tooltip>
                <Select density="dense" className="flex-1" aria-label={`Колонка для под-поля «${sf.title}»`}
                  value={inlineFields[sf.key] ?? ''} onValueChange={c => setSub(sf.key, c || undefined)} emptyItem="— не привязано —">
                  {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
                </Select>
              </div>
            ))}
            {compositeSubs.map(sf => {
              const open = expanded.has(sf.key);
              return (
                <div key={sf.key}>
                  <button type="button"
                    onClick={() => setExpanded(p => toggleInSet(p, sf.key))}
                    className="flex items-center gap-1 py-0.5 text-label-small text-on-surface-variant hover:text-on-surface">
                    {open ? <Icon icon={KeyboardArrowDown} size={18} /> : <Icon icon={ChevronRight} size={18} />}
                    <Tooltip content={`${sf.title} (${sf.key}) — составное поле`}><span className={`text-left ${MAP_LABEL}`}>{sf.title}</span></Tooltip>
                    {inlineFields[sf.key] && <span className="text-primary">•</span>}
                    <span className="text-on-surface-variant">(составное)</span>
                  </button>
                  {open && (
                    <div className="pl-3">
                      <CompositeFieldMapping field={sf} token={inlineFields[sf.key]} onChange={t => setSub(sf.key, t)}
                        columnNames={columnNames} allDocTypes={allDocTypes} depth={depth + 1} />
                    </div>
                  )}
                </div>
              );
            })}
            {scalarSubs.length === 0 && compositeSubs.length === 0 && (
              <p className="text-label-small text-on-surface-variant">У типа нет под-полей для маппинга.</p>
            )}
          </div>
          <p className="text-label-small text-on-surface-variant">Собирает объект из колонок — разовые данные этого документа.</p>
        </>
      )}
    </div>
  );
}

export function MappingEditor({
  source,
  schemaFields,
  tabularFields,
  allDocTypes,
  mapping,
  targetFieldKey,
  onChange,
  hideModeSelector = false,
  allowDocRef = false,
}: {
  // Узкий контракт вместо полного источника: редактору нужны ровно две вещи, а привязка приносит
  // урезанный DTO — требуя здесь DataSetSource, тип обещал бы поля, которых в ответе нет (issue #815).
  source: { cachedSchema: string; computedColumns?: ComputedColumn[] | null };
  schemaFields: SchemaField[];
  tabularFields: SchemaField[];
  allDocTypes: DocumentType[];
  mapping: Record<string, string>;
  targetFieldKey: string | null;
  onChange: (m: Record<string, string>, t: string | null) => void;
  /** Скрыть селектор «Режим использования» (для материализации на источнике — режима нет). */
  hideModeSelector?: boolean;
  /**
   * Показывать поля-ссылки на документы (`doc-ref`), заполняемые колонкой с Ид (issue #715).
   *
   * По умолчанию выключено намеренно. Осмысленно это только там, где строки источника САМИ несут
   * идентификаторы документов — то есть у системных источников вроде «Документы комплекта». В
   * обычной привязке к файлу колонка с чужим GUID — это почти наверняка недоразумение, и предлагать
   * её значило бы приглашать заполнять ссылку мусором.
   */
  allowDocRef?: boolean;
}) {
  // Вычисляемые колонки (Transformation) не персистятся в cachedSchema — доступны для маппинга только
  // если их алиасы явно домешать (issue #49; тот же паттерн, что в SourcesExpander.tsx).
  const columnNames = useMemo(() => {
    const computedAliases = (source.computedColumns ?? []).map(c => c.alias).filter(Boolean);
    return [...new Set([...parseSourceColumnNames(source.cachedSchema), ...computedAliases])];
  }, [source.cachedSchema, source.computedColumns]);

  // Поля, доступные для маппинга: для скалярного режима — поля документа,
  // для табличного — поля типа элемента (составной тип для `array`;
  // тип-документ, на который ссылается `doc-array`, — строки источника
  // разворачиваются в объекты его формы, см. DataSetResolver).
  // Что источнику вообще позволено заполнять — единым правилом (`bindableFields`): расчётные и
  // запертые поля отсеиваются здесь, а не в каждом из четырёх списков ниже и не у вызывающего.
  const effectiveFields = useMemo(() => {
    if (targetFieldKey === null) return bindableFields(schemaFields);
    const tabularField = tabularFields.find(f => f.key === targetFieldKey);
    if (!tabularField?.typeId) return [];
    const elementType = allDocTypes.find(dt => dt.id === tabularField.typeId);
    if (!elementType) return [];
    return bindableFields(resolveEffectiveFields(elementType, allDocTypes));
  }, [targetFieldKey, tabularFields, allDocTypes, schemaFields]);

  // Расчётные (issue #368/#397) и запертые (ТЗ CORE-20.2) сюда уже не доходят — их снял
  // `bindableFields` выше; тот же принцип действует в CompositeFieldMapping для под-полей.
  const scalarMappable = effectiveFields.filter(f => isScalarField(f) && f.type !== 'file');
  // Составные поля: ссылка на каталог ИЛИ встроенный объект — редактор в CompositeFieldMapping (issue #374).
  const complexMappable = effectiveFields.filter(f => f.type === 'complex' && f.typeId);
  // Файловые поля заполняются вложением, синтезированным из колонки-пути (+ опц. колонка-размер) той же строки.
  const fileMappable = effectiveFields.filter(f => f.type === 'file');
  // Ссылки на документы комплекта — обычная колонка с Ид (issue #715). Своего токена у них нет:
  // поле само объявляет тип, и сервер приводит ячейку к ссылке по объявленному типу поля.
  const docRefMappable = allowDocRef ? effectiveFields.filter(f => f.type === 'doc-ref') : [];

  function setTarget(t: string) {
    // При смене цели сбрасываем маппинг
    onChange({}, t === '' ? null : t);
  }
  function setCol(fieldKey: string, col: string) {
    const next = { ...mapping };
    if (col) next[fieldKey] = col;
    else delete next[fieldKey];
    onChange(next, targetFieldKey);
  }
  function setFile(f: SchemaField, column: string, sizeColumn: string) {
    const next = { ...mapping };
    if (column) next[f.key] = buildFileMapping({ column, sizeColumn });
    else delete next[f.key];
    onChange(next, targetFieldKey);
  }
  // Токен составного поля (@@ref/@@inline) от CompositeFieldMapping (issue #374).
  function setComplexToken(fieldKey: string, token: string | undefined) {
    const next = { ...mapping };
    if (token) next[fieldKey] = token; else delete next[fieldKey];
    onChange(next, targetFieldKey);
  }

  return (
    <div className="space-y-3 text-body-medium">
      {!hideModeSelector && (
        <div>
          <Select label="Режим использования" value={targetFieldKey ?? ''} onValueChange={setTarget}
            emptyItem="Скалярный — первая строка заполняет отдельные поля">
            {/* Тем же правилом, что и поля маппинга: запертую таблицу источник не заполняет.
                Сегодня объявление модуля таких полей не принимает, но выбор цели — ВТОРОЙ вход,
                и фильтр у одного из них вместо обоих и есть та дыра, которую здесь закрывают. */}
            {bindableFields(tabularFields).map(f => (
              <SelectItem key={f.key} value={f.key}>
                Табличный → {f.title} ({f.key}){f.type === 'doc-array' ? ' — документы' : ''}
              </SelectItem>
            ))}
          </Select>
        </div>
      )}

      <div>
        <label className="block text-body-small font-medium mb-1 text-on-surface-variant">
          Маппинг колонок файла → поля
          {targetFieldKey && <span className="ml-1 font-normal text-on-surface-variant">(поля «{tabularFields.find(f => f.key === targetFieldKey)?.title ?? targetFieldKey}»)</span>}
        </label>
        <div className="space-y-1.5">
          {scalarMappable.map(f => (
            <div key={f.key} className="flex items-center gap-2">
              <Tooltip content={`${f.title} (${f.key})`}>
                <span className={`w-56 shrink-0 text-body-small text-on-surface-variant ${MAP_LABEL}`}>
                  {f.title}
                </span>
              </Tooltip>
              <Select density="dense" className="flex-1" aria-label={`Колонка для «${f.title}»`}
                value={mapping[f.key] ?? ''} onValueChange={c => setCol(f.key, c)} emptyItem="— не привязано —">
                {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
              </Select>
            </div>
          ))}
          {complexMappable.map(f => (
            <CompositeFieldMapping key={f.key} field={f} token={mapping[f.key]}
              onChange={t => setComplexToken(f.key, t)}
              columnNames={columnNames} allDocTypes={allDocTypes} />
          ))}
          {fileMappable.map(f => {
            const fileMap = parseFileMapping(mapping[f.key]);
            return (
              <div key={f.key} className="flex items-center gap-2">
                <Tooltip content={`${f.title} (${f.key}) — файл-вложение`}>
                  <span className={`w-56 shrink-0 text-body-small text-on-surface-variant ${MAP_LABEL}`}>
                    {f.title} <span className="text-on-surface-variant">📎</span>
                  </span>
                </Tooltip>
                <Select density="dense" className="flex-1" aria-label={`Колонка с путём к файлу для «${f.title}»`}
                  value={fileMap?.column ?? ''} onValueChange={c => setFile(f, c, fileMap?.sizeColumn ?? '')} emptyItem="— не привязано —">
                  {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
                </Select>
                <Select density="dense" className="w-32" aria-label={`Колонка с размером файла в байтах для «${f.title}» (необязательно)`}
                  value={fileMap?.sizeColumn ?? ''} onValueChange={c => setFile(f, fileMap?.column ?? '', c)}
                  disabled={!fileMap?.column} emptyItem="без размера">
                  {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
                </Select>
              </div>
            );
          })}
          {docRefMappable.map(f => {
            const targetType = allDocTypes.find(dt => dt.id === f.typeId);
            return (
              <div key={f.key} className="flex items-center gap-2">
                <Tooltip content={`${f.title} (${f.key}) — ссылка на документ${targetType ? ` типа «${targetType.name}»` : ''}`}>
                  <span className={`w-56 shrink-0 text-body-small text-on-surface-variant flex items-center gap-1 ${MAP_LABEL}`}>
                    <Icon icon={LinkIcon} size={18} className="shrink-0 text-on-surface-variant" />
                    {f.title}
                  </span>
                </Tooltip>
                <Select density="dense" className="flex-1" aria-label={`Колонка для «${f.title}»`}
                  value={mapping[f.key] ?? ''} onValueChange={c => setCol(f.key, c)} emptyItem="— не привязано —">
                  {columnNames.map(c => <SelectItem key={c} value={c}>{c}</SelectItem>)}
                </Select>
                <span className="w-40 shrink-0 text-label-small text-on-surface-variant">колонка с Ид документа</span>
              </div>
            );
          })}
        </div>
        {scalarMappable.length === 0 && complexMappable.length === 0 && fileMappable.length === 0
          && docRefMappable.length === 0 && (
          <p className="text-body-small text-on-surface-variant">Нет доступных полей для маппинга</p>
        )}
      </div>
    </div>
  );
}
