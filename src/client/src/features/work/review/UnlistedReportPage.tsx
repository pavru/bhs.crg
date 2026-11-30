import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { useCan } from '@/shared/api/access';
import { REVIEW_CARD_KEY, REVIEW_JOURNAL_KEY, REVIEW_QUEUE_KEY } from '@/shared/api/workReview';
import { useUnlistedDetail, useUnlistedPhoto, WORK_UNLISTED_KEY, type BindingReport } from '@/shared/api/workUnlisted';
import { formatDate } from '@/shared/format/format';
import { Banner } from '@/shared/ui/Banner';
import { Button } from '@/shared/ui/Button';
import { useDocumentTitle } from '@/shared/ui/DocumentTitle';
import { PageHeader } from '@/shared/ui/PageHeader';
import { PhotoGallery, PhotoImage } from '@/shared/ui/PhotoGallery';
import { StatusText } from '@/shared/ui/StatusText';
import { apiError } from '@/shared/utils/apiError';
import { BindingReportPane } from './BindingReportPane';
import { UnlistedBindingDialog } from './UnlistedBindingDialog';

export function UnlistedReportPage() {
  const { reportId = '' } = useParams();
  const query = useUnlistedDetail(reportId);
  const [open, setOpen] = useState(false);
  const navigate = useNavigate();
  const cache = useQueryClient();
  const { permission } = useCan();
  const data = query.isError ? undefined : query.data;
  const title = data?.header.unlistedSiteName ?? 'Отчёт без стройки';
  useDocumentTitle(title);
  const subtitle = data && [data.header.employeeName, formatDate(data.header.date),
    data.header.shift === 'night' ? 'ночная смена' : 'дневная смена'].filter(Boolean).join(' · ');

  function done(id: string) {
    void cache.invalidateQueries({ queryKey: WORK_UNLISTED_KEY, refetchType: 'none' });
    void cache.invalidateQueries({ queryKey: REVIEW_QUEUE_KEY });
    void cache.invalidateQueries({ queryKey: [...REVIEW_CARD_KEY, id] });
    void cache.invalidateQueries({ queryKey: [...REVIEW_JOURNAL_KEY, id] });
    navigate(`/work-review/${encodeURIComponent(id)}`, { replace: true });
  }

  return <div className="h-full min-w-0 space-y-4 overflow-auto px-6 py-4">
    <PageHeader title={title} subtitle={subtitle} actions={<>
      <Button variant="text" onClick={() => navigate('/work-review?tab=unlisted')}>К очереди</Button>
      {data && permission('work.report.review') && data.targets.length > 0 && <Button variant="filled"
        onClick={() => setOpen(true)}>Привязать к стройке</Button>}
    </>} />
    {query.isPending && <p role="status" className="text-body-medium">Загрузка отчёта…</p>}
    {query.isError && <Banner tone="error">{apiError(query.error, 'Не удалось открыть отчёт без стройки.')}</Banner>}
    {data && <BindingReportPane title="Подан без стройки" report={data.report} labels={data.labels}
      lineAction={line => <UnlistedPhotos reportId={reportId} photos={line.photos} />} />}
    {data && open && <UnlistedBindingDialog key={reportId} detail={data} close={() => setOpen(false)} done={done} />}
  </div>;
}

function UnlistedPhotos({ reportId, photos }: { reportId: string; photos: BindingReport['lines'][number]['photos'] }) {
  const [selected, select] = useState<number | null>(null);
  const stored = photos.filter(photo => photo.state === 'stored');
  if (photos.length === 0) return null;
  return <div className="flex flex-wrap items-center gap-2">
    {photos.length > stored.length && <StatusText tone="neutral">Фото ожидают загрузки · {photos.length - stored.length}</StatusText>}
    {stored.map((photo, index) => <Button key={photo.id} variant="text" aria-label={`Открыть фото: ${photo.originalName || index + 1}`}
      onClick={() => select(index)}><UnlistedPhoto reportId={reportId} photoId={photo.id} preview /></Button>)}
    {selected !== null && stored.length > 0 && <PhotoGallery title="Фото строки" count={stored.length}
      initialIndex={selected} onClose={() => select(null)} renderPhoto={index => <UnlistedPhoto key={stored[index].id}
        reportId={reportId} photoId={stored[index].id} preview={false} />} />}
  </div>;
}

function UnlistedPhoto({ reportId, photoId, preview }: { reportId: string; photoId: string; preview: boolean }) {
  const file = useUnlistedPhoto(reportId, photoId, preview);
  if (file.data) return <PhotoImage source={file.data} alt={preview ? '' : 'Фото строки'}
    className={preview ? 'size-12 rounded-xs object-cover' : 'mx-auto max-h-[75vh] w-full object-contain'} />;
  if (preview) return <span>Фото</span>;
  if (file.isError) return <Banner tone="error" actions={[{ label: 'Повторить', onClick: () => void file.refetch() }]}>
    {apiError(file.error, 'Не удалось открыть фото.')}
  </Banner>;
  return <p role="status" className="text-body-medium">Загрузка фото…</p>;
}
