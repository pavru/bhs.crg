import { useState } from 'react';
import { createRoot } from 'react-dom/client';
import { Button } from '@/shared/ui/Button';
import { PageHeader } from '@/shared/ui/PageHeader';
import { readPublicInvitation } from './publicInvitation';
import '@fontsource/roboto/400.css';
import '@fontsource/roboto/500.css';
import '../../index.css';

const apkPath = '/m/bhs-crg-field.apk';

export function JoinPage() {
  const [checkingDownload, setCheckingDownload] = useState(false);
  const [message, setMessage] = useState('');
  const invitation = readPublicInvitation(new URL(location.href));

  async function download() {
    setCheckingDownload(true);
    setMessage('');
    try {
      const response = await fetch(apkPath, { method: 'HEAD', redirect: 'error' });
      if (!response.ok || response.headers.get('Content-Type')?.includes('text/html')) {
        setMessage('APK здесь недоступен. Попросите менеджера прислать файл установки.');
        return;
      }
      location.assign(apkPath);
    } catch {
      setMessage('Не удалось проверить файл установки. Попробуйте ещё раз.');
    } finally {
      setCheckingDownload(false);
    }
  }

  return <main className="mx-auto grid min-h-dvh max-w-lg content-center gap-5 p-5">
    <section className="grid gap-4 rounded-lg bg-surface p-5 text-on-surface">
      <PageHeader title="Приглашение в BHS.CRG" />
      {invitation ? <>
        <p className="break-all text-body-medium text-on-surface-variant">{invitation.address}</p>
        <p className="text-body-large">Если приложения ещё нет, скачайте APK и установите его. Затем снова откройте эту ссылку из сообщения.</p>
        <Button variant="outlined" loading={checkingDownload} onClick={() => void download()}>Скачать APK</Button>
        <p className="text-body-large">Если приложение установлено, откройте приглашение и подтвердите компанию.</p>
        <Button variant="filled" onClick={() => location.assign(invitation.intent)}>Открыть приглашение</Button>
        <details>
          <summary className="min-h-11 cursor-pointer py-2 text-label-large">Ввести вручную</summary>
          <p className="text-body-medium">Укажите адрес выше, режим «HTTPS · Доверие Android» и одноразовый код.</p>
          <p className="break-all py-2 font-mono text-body-medium">{invitation.code}</p>
        </details>
        <p role="status" className="text-body-medium text-on-surface-variant">{message}</p>
      </> : <p role="alert">Откройте полную HTTPS-ссылку из приглашения менеджера.</p>}
    </section>
  </main>;
}

const systemDark = matchMedia('(prefers-color-scheme: dark)').matches;
document.documentElement.dataset.theme = systemDark ? 'dark' : 'light';
createRoot(document.getElementById('root')!).render(<JoinPage />);
