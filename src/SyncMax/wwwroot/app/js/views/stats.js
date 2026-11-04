/*
  Экран «Статистика» — что перенесено между мессенджерами и что бот при этом скачал.

  Период выбирается переключателем (сегодня / месяц / год / всё время) и считается на
  сервере: в БД лежат только дневные строки, и суммировать их SQL-ом дешевле, чем возить
  их все в браузер ради четырёх вариантов. Смена периода — новый запрос, поэтому
  переключатель живёт ВНЕ перерисовываемой части: его видно и пока данные грузятся, и
  когда за период ничего не нашлось, — иначе из пустого дня было бы нечем выбраться.

  Графиков здесь намеренно нет: вопросы у экрана счётные («сколько», «куда», «чем занят
  объём»), и на них отвечают числа и доли, а не кривая. Полоски долей одноцветные — тип
  называет подпись рядом, цвет ничего не кодирует.
*/

import { api } from '../api.js';
import { el, clear, emptyState, button } from '../dom.js';
import { formatBytes, formatCount, plural } from '../format.js';

const ICON_STATS = ['M5 19V11', 'M12 19V5', 'M19 19v-5', 'M3.5 21.5h17'];
const ICON_WARN = ['M12 8.5v4.2', 'M12 16.2h0', 'M12 3.6 21 19.2H3Z'];

/** Периоды в порядке возрастания охвата; первый — то, что показывается при открытии. */
const PERIODS = [
    { code: 'day', label: 'Сегодня', empty: 'за сегодня' },
    { code: 'month', label: 'Месяц', empty: 'в этом месяце' },
    { code: 'year', label: 'Год', empty: 'в этом году' },
    { code: 'all', label: 'Всё время', empty: 'за всё время' }
];

/*
  Виды скачанного в порядке показа: сверху то, что обычно съедает объём. YouTube — это
  ролики, выкачанные по ссылке функцией «видео из ссылок»; в трафик пересылки они не
  входят (бот скачал их к себе), поэтому и живут в этой карточке, а не в предыдущей.
*/
const DOWNLOAD_KINDS = [
    { key: 'video', label: 'Видео и кружки' },
    { key: 'youtube', label: 'Видео по ссылкам' },
    { key: 'photo', label: 'Картинки' },
    { key: 'audio', label: 'Аудио и голосовые' },
    { key: 'file', label: 'Файлы' }
];

/** Крупная плитка с одним показателем. */
function statTile(value, label) {
    return el('div', { className: 'stat' }, [
        el('p', { className: 'stat__value', text: value }),
        el('p', { className: 'stat__label', text: label })
    ]);
}

/** Строка «подпись — значение» с полоской доли. Полоска одноцветная: доля — это величина. */
function meterRow(label, value, share) {
    return el('div', { className: 'meter' }, [
        el('div', { className: 'meter__head' }, [
            el('span', { className: 'meter__label', text: label }),
            el('span', { className: 'meter__value', text: value })
        ]),
        el('div', { className: 'meter__track' }, [
            el('div', { className: 'meter__fill', attrs: { style: `width: ${Math.round(share * 100)}%` } })
        ])
    ]);
}

/** Сообщения, доставленные в каждый мессенджер. Сторона названа по адресату, а не по источнику. */
function messagesCard(repost) {
    return el('section', { className: 'card' }, [
        el('p', { className: 'card__title', text: 'Переслано сообщений' }),
        el('div', { className: 'stat-grid' }, [
            statTile(formatCount(repost.toMaxMessages), 'в MAX'),
            statTile(formatCount(repost.toTgMessages), 'в TG')
        ]),
        el('p', {
            className: 'card__note',
            text: `Всего ${formatCount(repost.messages)} `
                + `${plural(repost.messages, 'сообщение', 'сообщения', 'сообщений')}.`
        })
    ]);
}

/** Объём пересылки — текст и вложения, ушедшие в каждую сторону. */
function trafficCard(repost) {
    return el('section', { className: 'card' }, [
        el('p', { className: 'card__title', text: 'Трафик пересылки' }),
        el('div', { className: 'stat-grid' }, [
            statTile(formatBytes(repost.toMaxBytes), 'в MAX'),
            statTile(formatBytes(repost.toTgBytes), 'в TG')
        ]),
        el('p', { className: 'card__note', text: `Всего ${formatBytes(repost.bytes)}.` })
    ]);
}

/**
 * Что бот скачал к себе: вложения пересланных сообщений и ролики по ссылкам. Виды без
 * единой штуки не показываются — пустая строка ничего не сообщает.
 */
function downloadsCard(downloads) {
    const rows = DOWNLOAD_KINDS
        .map((kind) => ({
            label: kind.label,
            count: downloads[`${kind.key}Count`],
            bytes: downloads[`${kind.key}Bytes`]
        }))
        .filter((row) => row.count > 0);

    const max = Math.max(...rows.map((row) => row.bytes), 1);

    return el('section', { className: 'card' }, [
        el('p', { className: 'card__title', text: 'Скачано медиа' }),
        el('div', { className: 'stat-grid' }, [
            statTile(formatCount(downloads.count), plural(downloads.count, 'файл', 'файла', 'файлов')),
            statTile(formatBytes(downloads.bytes), 'объём')
        ]),
        ...rows.map((row) => meterRow(
            `${row.label} · ${formatCount(row.count)}`,
            formatBytes(row.bytes),
            row.bytes / max
        )),
        el('p', {
            className: 'card__note',
            text: `Текст: ${formatCount(downloads.textCount)} `
                + `${plural(downloads.textCount, 'сообщение', 'сообщения', 'сообщений')} · `
                + `${formatBytes(downloads.textBytes)}. Объём файлов считается один раз — при скачивании.`
        })
    ]);
}

function linksCard(links) {
    if (links.length === 0) {
        return null;
    }

    return el('section', { className: 'card' }, [
        el('p', { className: 'card__title', text: 'По связкам' }),
        ...links.map((link) => el('div', { className: 'row' }, [
            el('div', { className: 'row__text' }, [
                el('p', { className: 'row__label', text: link.deleted ? 'Удалённая связка' : link.title }),
                el('p', { className: 'row__hint', text: formatBytes(link.bytes) })
            ]),
            el('span', { className: 'chip', text: formatCount(link.messages) })
        ]))
    ]);
}

export async function renderStats(container, ctx) {
    let period = PERIODS[0].code;

    // Номер запроса: переключатель кликают быстрее, чем отвечает сервер, и ответ на
    // предыдущий период не должен перерисовать экран поверх более свежего.
    let request = 0;

    const body = el('div', { className: 'stats__body' });

    function switcher() {
        return el('div', { className: 'segmented segmented--quad' }, PERIODS.map((item) => el('button', {
            className: 'segmented__item',
            text: item.label,
            attrs: { type: 'button', 'aria-pressed': String(period === item.code) },
            on: {
                click: () => {
                    if (period === item.code) return;
                    period = item.code;
                    // Перерисовываем и сам переключатель — у нажатой кнопки меняется aria-pressed.
                    clear(container).append(switcher(), body);
                    load();
                }
            }
        })));
    }

    async function load() {
        const ticket = ++request;
        clear(body).append(el('div', { className: 'skeleton' }), el('div', { className: 'skeleton' }));

        let stats;
        try {
            stats = await api.stats(period);
        } catch (error) {
            if (ticket !== request) return;
            clear(body).append(emptyState({
                paths: ICON_WARN,
                title: 'Не удалось загрузить',
                text: error.message,
                action: button('Повторить', { onClick: () => load() })
            }));
            return;
        }

        if (ticket !== request) return;

        // Аккаунты не связаны — считать нечего вообще, ни за какой период: показываем
        // приглашение вместо экрана целиком, вместе с переключателем.
        if (!stats.linked) {
            clear(container).append(emptyState({
                paths: ICON_STATS,
                title: 'Статистики пока нет',
                text: 'Она ведётся по паре связанных аккаунтов. Свяжите аккаунты на вкладке «Связки» — '
                    + 'и здесь появятся сообщения и объём.'
            }));
            return;
        }

        const empty = PERIODS.find((item) => item.code === period).empty;
        if (stats.repost.messages === 0 && stats.downloads.count === 0) {
            clear(body).append(emptyState({
                paths: ICON_STATS,
                title: 'Пусто',
                text: `Пересылок ${empty} не было. Выберите период пошире — счётчики за месяц, `
                    + 'год и всё время считаются отдельно.',
                action: button('Обновить', { onClick: () => load() })
            }));
            return;
        }

        clear(body).append(...[
            messagesCard(stats.repost),
            trafficCard(stats.repost),
            downloadsCard(stats.downloads),
            linksCard(stats.links)
        ].filter(Boolean));
    }

    clear(container).append(switcher(), body);
    await load();
}
