import { useState } from 'react';
import { Button } from '@/shared/ui/Button';
import { TextField } from '@/shared/ui/TextField';
import { IntegrationSettingsSection } from './IntegrationSettingsSection';
import { OnecSettingsSection } from './OnecSettingsSection';
import { EmailSettingsSection } from './EmailSettingsSection';
import { CollapsibleSection } from './CollapsibleSection';
import { UpdateSettingsSection } from './UpdateSettingsSection';
import { ImageMaintenanceSection } from './ImageMaintenanceSection';
import { OrphanObjectsSection } from './OrphanObjectsSection';
import { OrphanBlobsSection } from './OrphanBlobsSection';
import { MaterialLabelSection } from './MaterialLabelSection';
import { BackupSection } from './BackupSection';
import { GithubSettingsSection } from './GithubSettingsSection';
import { ProxySettingsSection } from './ProxySettingsSection';
import { BrandingSection } from './BrandingSection';
import { CompanySection } from './CompanySection';
import { ModuleSettingsSections } from './ModuleSettingsSections';
import { useMaxTemplateVersions } from './useMaxTemplateVersions';
import { PageHeader } from '@/shared/ui/PageHeader';

// ─── Main settings page ────────────────────────────────────────────────────────

export function SettingsPage() {
  // Template version limit setting
  const [maxVersions, setMaxVersions] = useMaxTemplateVersions();
  const [input, setInput] = useState(String(maxVersions));
  const [saved, setSaved] = useState(false);

  function handleSave(e: React.FormEvent) {
    e.preventDefault();
    const v = Number(input);
    if (!Number.isFinite(v) || v < 2) return;
    setMaxVersions(v);
    setSaved(true);
    setTimeout(() => setSaved(false), 2000);
  }

  return (
    <div className="px-6 py-4 max-w-3xl space-y-5">
      <PageHeader title="Параметры системы" />

      {/* ── Template versioning ────────────────────────────────────────────── */}
      <form onSubmit={handleSave}>
        <CollapsibleSection title="Шаблоны" storageKey="templates">
          <div>
            <p className="text-body-small text-on-surface-variant mb-2">
              При превышении система предложит удалить старые версии. Минимум — 2.
            </p>
            <TextField containerClassName="w-40" label="Максимум версий шаблона"
              type="number" min={2} max={100} value={input}
              onChange={e => { setInput(e.target.value); setSaved(false); }} />
          </div>
          <div className="flex items-center gap-3">
            <Button type="submit" variant="filled">Сохранить</Button>
            {saved && <span className="text-body-medium text-success">Сохранено</span>}
          </div>
        </CollapsibleSection>
      </form>

      {/* ── Название и логотип экземпляра (ТЗ CORE-25.1, issue #967) ─────────── */}
      <BrandingSection />

      {/* ── Компания: валюта учёта (ТЗ COST-7.2, issue #1248) ─────────────────── */}
      <CompanySection />

      {/* ── Настройки модулей (issue #1070): секция на модуль, у которого они есть ── */}
      <ModuleSettingsSections />

      {/* ── Прокси для внешних сервисов (issue #936) ─────────────────────────── */}
      <ProxySettingsSection />

      {/* ── Поиск и распознавание (интеграции) ─────────────────────────────── */}
      <IntegrationSettingsSection />
      <OnecSettingsSection />

      {/* ── Почта (SMTP) ───────────────────────────────────────────────────── */}
      <EmailSettingsSection />

      {/* ── Обновления системы (issue #813) ────────────────────────────────── */}
      <UpdateSettingsSection />

      <GithubSettingsSection />

      <ImageMaintenanceSection />

      <MaterialLabelSection />

      <OrphanObjectsSection />

      <OrphanBlobsSection />

      {/* ── Резервное копирование (issue #831: каталог копий на сервере) ────── */}
      <BackupSection />
    </div>
  );
}
