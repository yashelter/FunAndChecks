import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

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

test('CSV inspector targets the table and carries dashboard filters', () => {
  const link = dashboard.links.find(l => l.title === 'Экспорт CSV');
  const params = new URLSearchParams(link.url.split('?')[1]);
  assert.equal(params.get('inspect'), String(panel.id));
  assert.equal(params.get('inspectTab'), 'data');
  assert.ok(link.includeVars);
  assert.ok(!link.keepTime, 'Grafana must not append duplicate time parameters');
  assert.deepEqual(params.getAll('from'), ['${__from}']);
  assert.deepEqual(params.getAll('to'), ['${__to}']);
});
