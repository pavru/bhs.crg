import { describe, it, expect } from 'vitest';
import {
  assessBulkLink, bestSuggestion, collidingIdentities, docHaystackStems, relevance, weighted,
  tokenize, stem,
} from './qualityMatch';

/** Сертификат на автоматы EKF модели AV-125 — тот самый, на котором висело 69 связок (#552). */
const AV125 = [
  'EKF — автоматические выключатели',
  'Выключатели автоматические, торговой марки «EKF», модель: AV-125. Продукция изготовлена в соответствии с Директивами.',
];

const name = (s: string) => s;

describe('assessBulkLink (issue #552)', () => {
  /**
   * Главный случай разбора: к сертификату на автоматы AV-125 массовой привязкой прицепили
   * светильники, розетки и рамки. Ни одного сигнала при этом не было.
   */
  it('чужая продукция попадает в «не похоже»', () => {
    const r = assessBulkLink([
      'Выключатель автоматический AV-125 3P 80A EKF AVERES',
      'Светильник светодиодный DARKLUM встраиваемый',
      'Рамка-суппорт под 6 модулей Brava',
    ], name, AV125);

    expect(r.fits.map(name)).toEqual(['Выключатель автоматический AV-125 3P 80A EKF AVERES']);
    expect(r.mismatched).toHaveLength(2);
    expect(r.unverifiable).toHaveLength(0);
  });

  /**
   * И обратное, ради чего группы вообще разделены: голый артикул сравнивать НЕ С ЧЕМ. Ноль здесь
   * означает «непроверяемо», а не «неверно» — на живых данных таких 58 связок из 113, и красить их
   * тревогой значит приучить человека не смотреть на предупреждение.
   */
  it('артикул без слов — «непроверяемо», а не «не похоже»', () => {
    const r = assessBulkLink(['mb15-07-01m-54', 'as-32', '31502r'], name, AV125);

    expect(r.unverifiable).toHaveLength(3);
    expect(r.mismatched).toHaveLength(0);
    expect(r.fits).toHaveLength(0);
  });

  it('пустой выбор — пустая оценка', () => {
    const r = assessBulkLink([], name, AV125);
    expect(r).toEqual({ fits: [], unverifiable: [], mismatched: [] });
  });

  /**
   * Симметрия к предыдущему случаю: нечем проверять бывает и СО СТОРОНЫ ДОКУМЕНТА. У
   * нераспознанного «[PDF] Информационное письмо» слов нет вовсе, и без этой ветки предупреждение
   * срабатывало бы на 100 % привязок к нему — включая верные.
   */
  it('документ без слов — «непроверяемо», а не «не похоже»', () => {
    const r = assessBulkLink(['Светильник светодиодный DARKLUM'], name, ['[PDF] Информационное письмо']);

    expect(r.unverifiable).toHaveLength(1);
    expect(r.mismatched).toHaveLength(0);
  });

  /**
   * Короткие существительные — вся номенклатура («кабель», «лампа», «муфта») — по шесть букв, и
   * срез «длиннее шести» их склонения не сводил. На живых связках это ложно тревожило верную связку
   * кабеля РЭМЗ с сертификатом «Кабели силовые».
   */
  it('«кабель» и «кабели» — одно слово', () => {
    expect(stem('кабели')).toBe(stem('кабель'));

    const remz = ['Рыбинский электромонтажный завод — Кабели силовые', 'Кабели силовые с медными жилами ГОСТ 31996-2012'];
    const r = assessBulkLink(['Кабель ВВГнг(А)-FRLS 4х1,5 ГОСТ, РЭМЗ'], name, remz);

    expect(r.fits).toHaveLength(1);
  });

  it('склонения не мешают: «выключатели» и «выключатель» — одно слово', () => {
    expect(stem('выключатели')).toBe(stem('выключатель'));
    const hay = new Set(tokenize('Выключатели автоматические').map(stem));
    expect(relevance(weighted('Выключатель автоматический'), hay)).toBeGreaterThan(0.9);
  });
});

describe('bestSuggestion (issue #682)', () => {
  /** Библиотека для подсказок: имя + реквизиты каждого документа сведены в стог основ. */
  const lib = (...docs: [string, string[]][]) =>
    docs.map(([name, text]) => ({ doc: name, stems: docHaystackStems(name, text) }));

  const material = (...idValues: string[]) => ({ label: idValues.join(' · '), idValues });

  const LIBRARY = lib(
    ['Сертификат EKF AV-125', AV125],
    ['РЭМЗ — кабели силовые', ['Кабели силовые с медными жилами ГОСТ 31996-2012, РЭМЗ']],
  );

  it('верное совпадение предлагается', () => {
    const s = bestSuggestion(material('Выключатель автоматический AV-125 3P 80A EKF', 'av125-3p80'), LIBRARY);
    expect(s?.doc).toBe('Сертификат EKF AV-125');
  });

  /**
   * Тот самый расход двух линеек: у подсказок порог считался по ВСЕМ токенам, включая цифровые, и
   * светильник с цифрой «125» в наименовании набирал его на сертификате автоматов AV-125 — при том
   * что ручная привязка того же материала к тому же документу объявила бы его «не похожим» и
   * предупредила. Кнопка «Принять предложения» привязывала это молча.
   */
  it('не предлагает того, что ручная привязка объявила бы «не похоже»', () => {
    const светильник = material('Светильник DARKLUM 125');
    // предпосылка теста: по сырой релевантности документ материал бы прошёл
    expect(relevance(weighted(светильник.idValues.join(' ')), LIBRARY[0].stems)).toBeGreaterThan(0.34);
    expect(assessBulkLink([светильник.label], s => s, AV125).mismatched).toHaveLength(1);

    expect(bestSuggestion(светильник, LIBRARY)).toBeNull();
  });

  /**
   * И обратная сторона: артикул отсекать нельзя. Слов для проверки у него нет («непроверяемо», а не
   * «не похоже»), зато совпавший номер модели — сигнал сильнее любого слова.
   */
  it('артикул, совпавший с документом, подсказку даёт', () => {
    const s = bestSuggestion(material('av-125'), LIBRARY);
    expect(s?.doc).toBe('Сертификат EKF AV-125');
  });

  it('справочная единица в подписи не подменяет артикул при подборе', () => {
    const row = { label: 'A17 · Комплект', idValues: ['A17'] };
    const exact = 'A17 Автоматы выключатели силовые защиты электрические';
    const wrong = 'Комплекты крепежа болты винты гайки дюбели';
    expect(bestSuggestion(row, lib([exact, []], [wrong, []]))?.doc).toBe(exact);
  });

  it('производитель различает сертификаты с одинаковым артикулом', () => {
    const row = { label: 'A17 · Комплект · Север', idValues: ['A17', 'Север'] };
    const exact = 'A17 Север изделие крепление муфта стальная кабельная';
    const other = 'A17 Восток изделие крепление муфта стальная кабельная';
    expect(bestSuggestion(row, lib([other, []], [exact, []]))?.doc).toBe(exact);
    expect(assessBulkLink([row], item => item.idValues.join(' '), [other]).mismatched).toEqual([row]);
  });

  /**
   * Непохожий документ не должен уносить подсказку с собой. Он набирает максимум на цифрах, но
   * рядом в библиотеке стоит верный — просто с меньшим счётом. Проверка «после выбора лучшего»
   * оставляла строку вовсе без подсказки, хотя предложить было что.
   */
  it('лидер, набравший счёт на цифрах, не отменяет верный документ рядом', () => {
    const кабель = material('Кабель силовой РЭМЗ 125 3105');
    const библиотека = [
      // Совпадает ТОЛЬКО числами: ни одного общего слова — ручная привязка сказала бы «не похоже».
      { doc: 'Сертификат EKF AV-125', stems: docHaystackStems('Сертификат EKF AV-125', [...AV125, 'модель 3105']) },
      { doc: 'РЭМЗ — кабели силовые', stems: docHaystackStems('РЭМЗ — кабели силовые', ['Кабель силовой с медными жилами ГОСТ 31996-2012']) },
    ];
    expect(relevance(weighted(кабель.idValues.join(' ')), библиотека[0].stems))
      .toBeGreaterThan(relevance(weighted(кабель.idValues.join(' ')), библиотека[1].stems));

    expect(bestSuggestion(кабель, библиотека)?.doc).toBe('РЭМЗ — кабели силовые');
  });

  it('ничего похожего в библиотеке — подсказки нет', () => {
    expect(bestSuggestion(material('Рамка-суппорт под 6 модулей Brava'), LIBRARY)).toBeNull();
  });

  it('пустая библиотека и материал без значений — подсказки нет', () => {
    expect(bestSuggestion(material('Кабель ВВГнг'), [])).toBeNull();
    expect(bestSuggestion(material(''), LIBRARY)).toBeNull();
  });
});

describe('collidingIdentities (issue #585)', () => {
  const norm = (s: string) => s.trim().toLowerCase();
  const row = (key: string, ...idValues: string[]) => ({ key, idValues });

  it('одинаковый артикул при разных полных ключах — спор за связку', () => {
    const rows = [
      row('трубка тут нг 20/10 | t-1', 'Трубка ТУТ нг 20/10', 'T-1'),
      row('термоусаживаемая трубка | t-1', 'Термоусаживаемая трубка', 'T-1'),
    ];
    const colliding = collidingIdentities(rows, norm);
    expect([...colliding.keys()]).toHaveLength(2);
    expect(colliding.get('трубка тут нг 20/10 | t-1')).toEqual(['T-1']);
  });

  it('разные материалы без общих значений не спорят', () => {
    const rows = [row('трубка | t-1', 'Трубка', 'T-1'), row('кабель | k-9', 'Кабель', 'K-9')];
    expect(collidingIdentities(rows, norm).size).toBe(0);
  });

  /**
   * Одна и та же строка приходит дважды — из набора данных и из реквизитов. Ключ у неё один, спорить
   * ей не с кем, и тревожить этим нельзя: иначе значок висел бы на половине реестра и его перестали
   * бы замечать.
   */
  it('дубль одной строки спором не считается', () => {
    const rows = [row('трубка | t-1', 'Трубка', 'T-1'), row('трубка | t-1', 'Трубка', 'T-1')];
    expect(collidingIdentities(rows, norm).size).toBe(0);
  });

  it('пустые значения не сводят строки вместе', () => {
    const rows = [row('трубка | ', 'Трубка', ''), row('кабель | ', 'Кабель', '   ')];
    expect(collidingIdentities(rows, norm).size).toBe(0);
  });
});
