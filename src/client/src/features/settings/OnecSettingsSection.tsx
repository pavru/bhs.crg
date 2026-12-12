import { useState } from 'react';
import { isAxiosError } from 'axios';
import { useQueryClient } from '@tanstack/react-query';
import { hasPermission, NO_ACCESS, useAccess } from '@/shared/api/access';
import { onecStatusKey } from '@/shared/api/onecNomenclature';
import {
  checkOnecSettings, onecSettingsKey, saveOnecSettings, useOnecSettings,
  type OnecDraftOperation, type OnecKnownSource, type OnecSettings, type OnecSettingsRequest,
} from '@/shared/api/onecSettings';
import { formatDate } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { Checkbox } from '@/shared/ui/Checkbox';
import { Select, SelectItem } from '@/shared/ui/Select';
import { TextField } from '@/shared/ui/TextField';
import { CollapsibleSection } from './CollapsibleSection';

const messages: Record<string, string> = {
  'settings-changed': 'Настройку уже изменили. Загрузите текущие параметры и повторите правку.',
  'invalid-route': 'Проверьте адрес стандартного OData и режим локального HTTP.',
  'source-unavailable': 'Сервер BHS.CRG не смог подключиться к публикации. Проверьте адрес, сеть и сертификат.',
  'source-timeout': 'Публикация 1С не ответила за время проверки.',
  'source-access-denied': '1С отказала в доступе. Проверьте пароль и права на чтение справочников.',
  'source-resource-missing': 'В публикации отсутствует обязательный ресурс УНФ.',
  'incompatible-metadata': 'Метаданные публикации не соответствуют профилю УНФ.',
  'invalid-selection': 'Публикация вернула неподдерживаемый ответ справочника.',
  'password-required': 'Введите пароль 1С заново.',
  'credentials-not-configured': 'Укажите логин и пароль 1С.',
  'legacy-source-conflict': 'Серверная конфигурация указывает на другую инфобазу.',
  'route-not-confirmed': 'Серверная публикация изменилась после активации. Проверьте реквизиты базы.',
  'source-not-configured': 'Для переноса нужны полные параметры OnecOData.',
  'confirmation-required': 'Подтвердите выбранное действие.',
};

function errorMessage(error: unknown) {
  const code: unknown = isAxiosError(error) ? error.response?.data?.code : undefined;
  return (typeof code === 'string' && messages[code]) || 'Не удалось выполнить операцию с подключением к 1С.';
}

const operationLabels = {
  save: 'Сохранить',
  replace: 'Заменить базу',
  return: 'Вернуть базу',
  migrate: 'Перенести',
};

function sourceLabel(source: OnecKnownSource) {
  const date = source.publishedAt ? formatDate(source.publishedAt) : null;
  return date ? `УНФ · снимок от ${date} · ${source.id}` : `УНФ · ${source.id}`;
}

export function OnecSettingsSection() {
  const { data: access = NO_ACCESS } = useAccess();
  return hasPermission(access, 'core.system.manage') ? <OnecSettingsPanel /> : null;
}

function OnecSettingsPanel() {
  const query = useOnecSettings();
  const client = useQueryClient();
  const [notice, setNotice] = useState('');
  const settings = query.data;
  const status = settings?.enabled ? 'Обмен включён'
    : settings?.legacyAvailable ? 'Настройки сервера'
    : settings?.sourceId ? 'Обмен выключен' : 'Не настроено';

  function saved(value: OnecSettings, message: string) {
    setNotice(message);
    client.setQueryData(onecSettingsKey, value);
    void client.invalidateQueries({ queryKey: onecStatusKey });
  }

  return <CollapsibleSection title="Подключение к 1С" storageKey="onec" right={settings &&
    <span className={settings.enabled ? 'text-label-large text-success' : 'text-label-large text-on-surface-variant'}>
      {status}
    </span>
  }>
    {query.isPending && <p role="status">Загрузка подключения…</p>}
    {query.isError && <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void query.refetch() }]}>
      Не удалось прочитать параметры подключения.
    </Banner>}
    {notice && <Banner tone="success">{notice}</Banner>}
    {settings && <OnecSettingsForm key={settings.version} settings={settings} onSaved={saved}
      onReload={() => void query.refetch()} onDraft={() => setNotice('')} />}
  </CollapsibleSection>;
}

function OnecSettingsForm({ settings, onSaved, onReload, onDraft }: {
  settings: OnecSettings;
  onSaved: (value: OnecSettings, message: string) => void;
  onReload: () => void;
  onDraft: () => void;
}) {
  const legacy = settings.legacyAvailable && !settings.legacyConflict;
  const [operation, setOperation] = useState<OnecDraftOperation | null>(legacy ? null : 'save');
  const [url, setUrl] = useState(settings.baseUrl ?? '');
  const [username, setUsername] = useState(settings.username ?? '');
  const [password, setPassword] = useState('');
  const [allowLocalHttp, setAllowLocalHttp] = useState(settings.allowLocalHttp);
  const [target, setTarget] = useState('');
  const [confirmed, setConfirmed] = useState(false);
  const [checked, setChecked] = useState(false);
  const [error, setError] = useState('');
  const [stale, setStale] = useState(false);
  const [pending, setPending] = useState<'check' | 'save' | null>(null);
  const previous = settings.sources.filter(source => source.id !== settings.sourceId);
  const current = settings.sources.find(source => source.id === settings.sourceId);
  const changedAddress = !!settings.sourceId && url.trim() !== settings.baseUrl;
  const localHttp = url.trim().startsWith('http:');
  const requiresPassword = operation !== 'save' || !settings.passwordAvailable || changedAddress
    || username !== settings.username;
  const blocked = pending !== null || stale;
  const showExchangeToggle = (operation === null || operation === 'save')
    && (settings.enabled || !!settings.baseUrl && settings.passwordAvailable);
  const consequence = operation === 'replace'
    ? 'Прежние снимок, история и сопоставления сохранятся у текущей базы. Для новой базы потребуется включить обмен.'
    : operation === 'return' ? 'Выбранная база откроется со своим снимком, историей и сопоставлениями. Для неё потребуется включить обмен.'
    : operation === 'migrate' ? 'Пароль будет зашифрован. Состояние обмена, идентификатор базы и связанные данные сохранятся.'
    : operation === 'save' && changedAddress && url.trim() ? 'Убедитесь, что адрес относится к выбранной инфобазе. Снимок и сопоставления останутся у неё.'
    : '';
  const confirmation = operation === 'replace' ? 'Подключаю другую инфобазу'
    : operation === 'return' ? 'Реквизиты относятся к выбранной прежней базе'
    : operation === 'migrate' ? 'Подтверждаю перенос настроек сервера'
    : 'Адрес относится к той же инфобазе';
  const formReady = operation === 'migrate' || !!url.trim() && !!username.trim()
    && (!requiresPassword || !!password) && (!localHttp || allowLocalHttp) && (operation !== 'return' || !!target);

  function invalidate() {
    setChecked(false);
    setError('');
    setConfirmed(false);
    onDraft();
  }

  function begin(next: OnecDraftOperation | null) {
    invalidate();
    setOperation(next);
    setUrl(next === 'save' ? settings.baseUrl ?? '' : '');
    setUsername(next === 'save' ? settings.username ?? '' : '');
    setAllowLocalHttp(next === 'save' && settings.allowLocalHttp);
    setPassword('');
    setTarget('');
  }

  async function submit(action: 'check' | 'save', toggle?: 'enable' | 'disable') {
    if (blocked || !toggle && !operation) return;
    const request: OnecSettingsRequest = toggle ? { operation: toggle } : operation === 'migrate'
      ? { operation, confirmed }
      : { operation: operation!, baseUrl: url.trim(), username, password, allowLocalHttp: localHttp && allowLocalHttp,
        sourceId: target || undefined, confirmed };
    setError('');
    setChecked(false);
    setPending(action);
    onDraft();
    try {
      if (action === 'check') {
        await checkOnecSettings(settings.version, request);
        setChecked(true);
      } else {
        const value = await saveOnecSettings(settings.version, request);
        const message = toggle === 'enable' ? 'Подключение проверено. Обмен включён.'
          : toggle === 'disable' ? 'Обмен выключен. Снимок и сопоставления сохранены.'
          : operation === 'migrate' ? 'Настройки перенесены. Прежние переменные OnecOData можно удалить из развёртывания.'
          : 'Подключение проверено и сохранено.';
        onSaved(value, message);
      }
    } catch (failure) {
      setError(errorMessage(failure));
      if (isAxiosError(failure) && failure.response?.data?.code === 'settings-changed') {
        setStale(true);
        setPassword('');
      }
    } finally {
      setPending(null);
    }
  }

  return <>
    <div className="flex flex-wrap justify-between items-center gap-3">
      <div>
        <p className="text-title-small">1С УНФ</p>
        {current && <p className="text-body-small text-on-surface-variant break-all">
          {current.id} · {current.publishedAt
            ? `Снимок от ${formatDate(current.publishedAt)}`
            : 'Снимок ещё не получен'}
        </p>}
      </div>
      {showExchangeToggle &&
        <Button variant="outlined" disabled={blocked}
          onClick={() => void submit('save', settings.enabled ? 'disable' : 'enable')}>
          {settings.enabled ? 'Выключить обмен' : 'Включить обмен'}
        </Button>}
    </div>

    {legacy && <Banner tone="info">Приложение использует настройки сервера OnecOData. Перенесите их для управления из приложения.</Banner>}
    {settings.legacyConflict && <Banner tone="warning">
      OnecOData указывает на другую инфобазу. Введите реквизиты выбранной базы или подтвердите замену.
    </Banner>}
    {settings.hasPassword && !settings.passwordAvailable &&
      <Banner tone="warning">Не удалось расшифровать пароль. Введите его заново.</Banner>}
    {settings.managed && settings.sourceId && !settings.baseUrl &&
      <Banner tone="info">Введите реквизиты выбранной базы и отдельно включите обмен.</Banner>}

    {operation && <div className="space-y-4">
      {operation === 'migrate' && settings.legacy && <div className="text-body-medium break-all">
        <p>Инфобаза {settings.legacy.legacySourceId}</p>
        <p>{settings.legacy.baseUrl}</p>
        <p>Логин {settings.legacy.username}</p>
      </div>}
      {operation === 'return' && <Select label="Прежняя база" value={target} disabled={blocked}
        placeholder="Выберите базу" onValueChange={value => {
          begin('return');
          setTarget(value);
        }}>
        {previous.map(source => <SelectItem key={source.id} value={source.id}>{sourceLabel(source)}</SelectItem>)}
      </Select>}
      {operation !== 'migrate' && <>
        <TextField label="Адрес стандартного OData" value={url} disabled={blocked} maxLength={2048}
          hint="Корень публикации УНФ заканчивается на /odata/standard.odata/"
          onChange={event => {
            invalidate();
            setUrl(event.target.value);
            setAllowLocalHttp(false);
          }} />
        {localHttp && <Checkbox label="Разрешить HTTP для локального стенда" checked={allowLocalHttp}
          description="Пароль передаётся открыто. Только для адреса петли или частной сети."
          disabled={blocked} onChange={value => { invalidate(); setAllowLocalHttp(value); }} />}
        <div className="grid gap-4 sm:grid-cols-2">
          <TextField label="Логин 1С" value={username} disabled={blocked} maxLength={256} autoComplete="off"
            onChange={event => { invalidate(); setUsername(event.target.value); }} />
          <TextField label="Пароль" type="password" value={password} autoComplete="new-password" maxLength={4096}
            disabled={blocked} hint={requiresPassword ? 'Введите пароль 1С' : 'Пароль сохранён. Заполните поле для замены.'}
            onChange={event => { invalidate(); setPassword(event.target.value); }} />
        </div>
      </>}
      {consequence && <>
        <p className="text-body-medium">{consequence}</p>
        <Checkbox label={confirmation} checked={confirmed} disabled={blocked} onChange={setConfirmed} />
      </>}
    </div>}

    {error && <Banner tone="error" actions={stale ? [{ label: 'Перечитать', onClick: onReload }] : undefined}>{error}</Banner>}
    {checked && <Banner tone="success">Профиль УНФ подходит. Обязательные справочники доступны для чтения.</Banner>}
    {operation && <div className="flex flex-wrap gap-2">
      <Button variant="outlined" disabled={blocked || !formReady} loading={pending === 'check'}
        onClick={() => void submit('check')}>Проверить</Button>
      <Button variant="filled" disabled={blocked || !formReady || !!consequence && !confirmed} loading={pending === 'save'}
        onClick={() => void submit('save')}>{operationLabels[operation]}</Button>
      <Button disabled={blocked} onClick={() => begin(legacy ? null : 'save')}>
        {operation === 'save' ? 'Сбросить правки' : 'Отмена'}
      </Button>
    </div>}
    {(operation === null || operation === 'save') && <div className="flex flex-wrap gap-2">
      {legacy && <Button variant="filled" disabled={blocked} onClick={() => begin('migrate')}>Перенести настройки</Button>}
      {!legacy && settings.sourceId && <Button disabled={blocked} onClick={() => begin('replace')}>Заменить базу</Button>}
      {!legacy && previous.length > 0 && <Button disabled={blocked} onClick={() => begin('return')}>Вернуться к прежней базе</Button>}
    </div>}
  </>;
}
