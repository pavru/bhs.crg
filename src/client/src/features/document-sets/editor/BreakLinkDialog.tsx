import { ConfirmDialog } from '@/shared/ui/ConfirmDialog';
import { ScopeReachNote } from '@/features/quality-docs/ScopeReachNote';
import type { MaterialQualityLink } from '@/shared/api/qualityDocs';
import { SCOPE_LABELS } from '@/shared/api/types';

/**
 * Подтверждение разрыва связи (issue #682; вынесено из вкладки в #1032).
 *
 * `shadowedBy` отвечает на вопрос, который по экрану не виден: под снимаемой связкой может лежать
 * другая, с уровня пошире, — и тогда материал без документа качества НЕ останется.
 */
export function BreakLinkDialog({ breaking, setBreaking, shadowedBy, otherMaterials, sharedLegacy, removeLink }: {
  breaking: { link: MaterialQualityLink; label: string } | null;
  setBreaking: (v: null) => void;
  shadowedBy: (link: MaterialQualityLink) => MaterialQualityLink | null;
  otherMaterials: string[];
  sharedLegacy: boolean;
  removeLink: (id: string) => Promise<unknown>;
}) {
  const fallback = breaking ? shadowedBy(breaking.link) : null;
  const otherNames = otherMaterials.slice(0, 3).map(name => `«${name}»`).join(', ');
  return (
    <ConfirmDialog
      open={!!breaking} onOpenChange={o => { if (!o) setBreaking(null); }}
      title="Разорвать связь?"
      description={breaking ? (
        <>
          <p className="mb-2">{breaking.label}</p>
          {fallback ? (
            <p>Материал без документа качества НЕ останется: под этой связкой лежит другая, уровня
              {' '}«{SCOPE_LABELS[fallback.scope]}», с документом
              {' '}<b>{fallback.qualityDocumentName}</b> — при генерации
              подставится он. Чтобы материал остался пустым, снимите и её.</p>
          ) : (
            <p>Материал останется без документа качества — при генерации поле документа качества
              будет пустым.</p>
          )}
          {otherMaterials.length > 0 && (
            <p className="mt-2 text-warning">
              Снятие связи также затронет {otherNames}{otherMaterials.length > 3 && ` и ещё ${otherMaterials.length - 3}`}.
            </p>
          )}
          {sharedLegacy && (
            <p className="mt-2 text-warning">
              Это общая связь по прежнему ключу. Она снимется у всех материалов с этим ключом в её области действия.
            </p>
          )}
          <ScopeReachNote links={[breaking.link]} />
        </>
      ) : ''}
      confirmLabel="Разорвать" errorTitle="Не удалось снять связь"
      onConfirm={() => { if (breaking) return removeLink(breaking.link.id); }}
    />
  );
}
