import { useRef } from 'react';
import { useNavigate, useSearchParams } from 'react-router';
import { useCan } from '@/shared/api/access';
import { useClassificationTrees } from '@/shared/api/classificationTrees';
import { CLASSIFICATION_TREE_ENUM, useListEnumTypes } from '@/shared/api/enumTypes';
import { NARROW, useMedia } from '@/shared/hooks/useMedia';
import { Button, IconButton } from '@/shared/ui/Button';
import { Card } from '@/shared/ui/Card';
import { ArrowBack, Folder } from '@/shared/ui/icons';
import { focusFromLayer } from '@/shared/ui/layerFocus';
import { ListItem } from '@/shared/ui/ListItem';
import { PageHeader } from '@/shared/ui/PageHeader';
import { SideSheet } from '@/shared/ui/SideSheet';
import { apiError } from '@/shared/utils/apiError';
import { ClassificationTreePanel } from './ClassificationTreePanel';

export function ClassificationTreesPage() {
  const can = useCan();
  const narrow = useMedia(NARROW);
  const navigate = useNavigate();
  const [params, setParams] = useSearchParams();
  const trees = useClassificationTrees();
  const canConfigure = can.permission('core.types.edit') && can.permission('core.types.read');
  const { data: enums } = useListEnumTypes(canConfigure);
  const enumeration = canConfigure ? enums?.find(type => type.code === CLASSIFICATION_TREE_ENUM) : undefined;
  const code = params.get('tree');
  const current = trees.data?.find(tree => tree.code === code);
  const list = useRef<HTMLElement>(null);
  const selectedRow = useRef<HTMLLIElement>(null);

  function choose(tree: string) {
    setParams({ tree }, { replace: true });
  }
  function close() {
    const target = selectedRow.current?.querySelector('button') ?? list.current;
    setParams({}, { replace: true });
    requestAnimationFrame(() => {
      if (target?.isConnected) focusFromLayer(target);
    });
  }

  const panel = current && <ClassificationTreePanel key={current.code}
    code={current.code} initialBranch={params.get('branch') ?? ''} canEdit={can.permission('core.catalog.edit')} />;

  return <div className="space-y-4 px-6 py-4">
    <PageHeader title="Деревья групп" subtitle="Общие данные" icon={
      <IconButton icon={ArrowBack} label="К системному каталогу" onClick={() => void navigate('/common-data')} />
    } actions={enumeration && <Button variant="outlined" onClick={() => void navigate(
      `/field-types?${new URLSearchParams({ mode: 'enum', type: enumeration.id })}`,
    )}>Настроить перечисление</Button>} />

    <div className="grid items-start gap-4 md:grid-cols-2">
      <section ref={list} tabIndex={-1} aria-label="Пользовательские деревья">
        <Card title="Пользовательские деревья">
          {trees.isPending && <p role="status">Загрузка деревьев…</p>}
          {trees.isError && <>
            <p role="alert" className="text-error">{apiError(trees.error, 'Деревья не загрузились')}</p>
            <Button variant="outlined" loading={trees.isFetching} onClick={() => void trees.refetch()}>Повторить чтение</Button>
          </>}
          {trees.isSuccess && (trees.data.length > 0
            ? <ul>{trees.data.map(tree => <li key={tree.code} ref={current?.code === tree.code ? selectedRow : undefined}>
              <ListItem headline={tree.label} supporting={tree.code} icon={Folder}
                selected={current?.code === tree.code} onClick={() => choose(tree.code)} />
            </li>)}</ul>
            : <p>Пользовательских деревьев пока нет.</p>)}
          {trees.isSuccess && code && !current && <p role="alert">Выбранное дерево недоступно.</p>}
        </Card>
      </section>
      {narrow ? <SideSheet variant="modal" open={!!current} onClose={close} title={current?.label ?? 'Дерево групп'}>
        {panel}
      </SideSheet> : <section aria-label="Панель дерева" onKeyDown={event => {
        if (current && event.key === 'Escape' && !event.defaultPrevented && event.currentTarget.contains(event.target as Node))
          close();
      }}>
        <Card title={current ? <span className="flex items-center gap-2">
          <IconButton icon={ArrowBack} label="Закрыть дерево" onClick={close} />
          <span className="break-words">{current.label}</span>
        </span> : 'Дерево групп'}>
          {panel ?? <p>Выберите дерево в списке.</p>}
        </Card>
      </section>}
    </div>
  </div>;
}
