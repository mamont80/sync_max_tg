/* Общие подписи для интерфейса — отдельным модулем, чтобы экраны не зависели друг от друга. */

/** Направление пересылки, как оно хранится в chat_links.repost_type. */
export const DIRECTION_LABEL = {
    both: 'MAX ⇄ TG',
    max_to_tg: 'MAX → TG',
    tg_to_max: 'TG → MAX'
};

export const DIRECTION_HINT = {
    both: 'Сообщения переносятся в обе стороны.',
    max_to_tg: 'Сообщения переносятся только из MAX в Telegram.',
    tg_to_max: 'Сообщения переносятся только из Telegram в MAX.'
};

const KIND_LABEL = { chat: 'группа', channel: 'канал' };

const BYTE_UNITS = ['Б', 'КБ', 'МБ', 'ГБ', 'ТБ'];

/** Объём с единицей: 1536 -> «1,5 КБ». Дробная часть — только у мелких значений. */
export function formatBytes(bytes) {
    let value = Number(bytes) || 0;
    let unit = 0;

    while (value >= 1024 && unit < BYTE_UNITS.length - 1) {
        value /= 1024;
        unit++;
    }

    const digits = unit > 0 && value < 10 ? 1 : 0;
    return `${value.toFixed(digits).replace('.', ',')} ${BYTE_UNITS[unit]}`;
}

/** Число с разделением разрядов неразрывным пробелом: 12345 -> «12 345». */
export function formatCount(value) {
    return String(Number(value) || 0).replace(/\B(?=(\d{3})+(?!\d))/g, ' ');
}

/** Правильная форма слова при числе: 1 сообщение, 2 сообщения, 5 сообщений. */
export function plural(count, one, few, many) {
    const n = Math.abs(Number(count) || 0) % 100;
    const last = n % 10;

    if (n > 10 && n < 20) return many;
    if (last > 1 && last < 5) return few;
    if (last === 1) return one;
    return many;
}

/**
 * Название стороны связки. У связок, созданных до миграции M005, названий по сторонам
 * нет — тогда показываем хотя бы тип чата, а не пустое место.
 */
export function sideName(title, kind) {
    if (title) return title;
    return KIND_LABEL[kind] ? `Без названия (${KIND_LABEL[kind]})` : 'Без названия';
}
