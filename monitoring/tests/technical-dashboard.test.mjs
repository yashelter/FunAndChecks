import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';

const dashboard = JSON.parse(readFileSync(new URL('../dashboards/technical.json', import.meta.url), 'utf8'));
const [panel] = dashboard.panels;
const { regExp } = panel.transformations.find(t => t.id === 'extractFields').options;
const pattern = new RegExp(regExp.slice(1, -1));
const prefix = '2026-12-17 21:16:49.334 +00:00 [INF] [Api] ';

test('HTTP fields and exception stay in one row', () => {
  const error = 'Exception\r\n   at Example';
  const line = prefix + '[RequestId:a:1] HTTP GET /api/me/queue-events responded 500 in 4.8058 ms | UserId=anonymous | IP=::1\r\n' + error;
  assert.deepEqual({ ...pattern.exec(line).groups }, {
    severity: 'INF', component: 'Api', request: 'a:1', method: 'GET', path: '/api/me/queue-events',
    status: '500', elapsed: '4.8058', user: 'anonymous', ip: '::1', message: error
  });
});

test('legacy, empty request IDs and unrecognized lines retain their messages', () => {
  const message = 'Failure\n   at Example';
  for (const header of [prefix, prefix + '[RequestId:] ', '']) {
    assert.equal(pattern.exec(header + message).groups.message, message);
  }
});

test('CSV export downloads filtered rows with the selected time range', async () => {
  const link = dashboard.links.find(l => l.title === 'Экспорт CSV');
  const page = new URL(link.url.replace('${__from}', '1800000000000').replace('${__to}', '1800000015000'), 'https://example.org');
  const root = new URL('../../Frontend/wwwroot/', import.meta.url);
  const html = readFileSync(new URL(page.pathname.slice(1), root), 'utf8');
  const script = readFileSync(new URL(html.match(/src="\/([^"]+)"/)[1], root), 'utf8');
  assert.ok(script.includes(regExp));
  assert.ok(link.includeVars);
  assert.ok(!link.keepTime);
  page.searchParams.set('var-Text', 'a "b" & c');
  page.searchParams.set('var-Level', '$__all');
  page.searchParams.set('var-Source', 'Api');
  let request, file, clicks = 0;
  const anchor = { click() { clicks++; } };
  await runInNewContext(script, {
    location: page, URLSearchParams, Blob,
    URL: { createObjectURL(blob) { file = blob; return 'blob:test'; } },
    document: { querySelector: selector => selector === 'a' ? anchor : {} },
    fetch: async url => {
      request = new URL(url, page);
      return Response.json({ data: { result: [
        { values: [['1800000000000000000', prefix + '=1+2']] },
        { values: [['1800000001000000000', prefix + 'Example "quoted"\nline']] }
      ] } });
    }
  });
  assert.equal(request.pathname, '/metrics/api/datasources/proxy/uid/funandchecks-loki/loki/api/v1/query_range');
  assert.equal(request.searchParams.get('start'), '1800000000000000000');
  assert.equal(request.searchParams.get('end'), '1800000015000000000');
  assert.equal(request.searchParams.get('query'), '{job="funandchecks",log_kind="technical", source="Api"} |= ' + JSON.stringify('a "b" & c') + ' |= ""');
  assert.equal(clicks, 1);
  const text = await file.text();
  assert.ok(text.includes('"Example ""quoted""\nline"'));
  assert.ok(text.includes("'=1+2"));
  assert.ok(text.indexOf('Example') < text.indexOf('=1+2'));
});
