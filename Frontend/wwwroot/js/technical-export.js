const pattern = /^(?:\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[(?<severity>[A-Z]{3})\] \[(?<component>[^\]]*)\] (?:\[RequestId:(?<request>[^\]]*)\] )?)?(?:HTTP (?<method>[A-Z]+) (?<path>.*?) responded (?<status>\d{3}) in (?<elapsed>[\d.,]+) ms(?: \| UserId=(?<user>[^|\r\n]*?) \| IP=(?<ip>\S+))?(?=\r?\n|$)\s*)?(?<message>[\s\S]*)$/;
const columns = ['severity', 'method', 'status', 'path', 'elapsed', 'message', 'user', 'ip', 'component', 'request'];

function queryUrl(params) {
    const from = params.get('from');
    const to = params.get('to');
    if (!/^\d{13}$/.test(from) || !/^\d{13}$/.test(to) || from >= to) {
        throw new Error('Проверьте начало и конец периода в Grafana.');
    }

    const value = name => params.get('var-' + name) || '';
    const match = (label, name) => {
        const filter = value(name);
        return !filter || filter === '$__all' ? '' : ', ' + label + '=' + JSON.stringify(filter);
    };
    const labels = match('level', 'Level') + match('source', 'Source') + match('source_kind', 'Origin');
    const query = '{job="funandchecks",log_kind="technical"' + labels + '} |= ' +
        JSON.stringify(value('Text')) + ' |= ' + JSON.stringify(value('RequestId'));
    return '/metrics/api/datasources/proxy/uid/funandchecks-loki/loki/api/v1/query_range?' +
        new URLSearchParams({ query, start: from + '000000', end: to + '000000', direction: 'backward', limit: '1000' });
}

function cell(value = '') {
    const prefix = /^\s*[=+@-]|^[\t\r\n]/.test(value) ? "'" : '';
    return '"' + prefix + value.replaceAll('"', '""') + '"';
}

function csv(rows) {
    const lines = ['Время (UTC);Уровень;Метод;Код;Путь;Время, мс;Сообщение;ID пользователя;IP;Компонент;RequestId'];
    rows.sort(([a], [b]) => b.localeCompare(a));
    for (const [timestamp, line] of rows) {
        const fields = pattern.exec(line).groups;
        const time = new Date(Number(timestamp.slice(0, -6))).toISOString();
        lines.push([time, ...columns.map(key => fields[key])].map(cell).join(';'));
    }
    return '\uFEFF' + lines.join('\r\n');
}

async function download() {
    const status = document.querySelector('[role=status]');
    const link = document.querySelector('a');
    try {
        const response = await fetch(queryUrl(new URLSearchParams(location.search)), { redirect: 'manual', cache: 'no-store' });
        if (response.type === 'opaqueredirect' || [401, 403].includes(response.status)) {
            throw new Error('Откройте мониторинг заново и проверьте права доступа.');
        }
        if (!response.ok) {
            throw new Error('Ошибка выгрузки Grafana (HTTP ' + response.status + ').');
        }
        const { data } = await response.json();
        const rows = data.result.flatMap(stream => stream.values);
        if (!rows.length) {
            status.textContent = 'За выбранный период по этим фильтрам событий нет.';
            return;
        }
        link.href = URL.createObjectURL(new Blob([csv(rows)], { type: 'text/csv;charset=utf-8' }));
        link.hidden = false;
        status.textContent = 'Количество записей в CSV — ' + rows.length + '. Если загрузка не началась, нажмите ссылку.';
        link.click();
    } catch (error) {
        status.textContent = error instanceof TypeError || error instanceof SyntaxError
            ? 'Не удалось получить данные Grafana. Проверьте подключение и повторите выгрузку.'
            : error.message;
    }
}

download();
