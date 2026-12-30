import { strict as assert } from 'assert';
import { test } from 'node:test';
import { viewerAllowListCode } from '../lib/viewer-allow-list';

const request = { uri: '/' };

function answer(ranges: string[], ip: string): unknown {
  const handler = new Function(`${viewerAllowListCode(ranges)}; return handler;`)();
  return handler({ request, viewer: { ip } });
}

const allowed = (ranges: string[], ip: string) => assert.equal(answer(ranges, ip), request, `${ip} in ${ranges}`);
const refused = (ranges: string[], ip: string) =>
  assert.deepEqual(answer(ranges, ip), { statusCode: 403, statusDescription: 'Forbidden' }, `${ip} not in ${ranges}`);

test('IPv4 ranges', () => {
  allowed(['203.0.113.7/32'], '203.0.113.7');
  refused(['203.0.113.7/32'], '203.0.113.8');
  allowed(['198.51.100.128/25'], '198.51.100.255');
  refused(['198.51.100.128/25'], '198.51.100.127');
  allowed(['10.0.0.0/8', '203.0.113.7/32'], '203.0.113.7');
  allowed(['198.51.100.9/24'], '198.51.100.200');
});

test('IPv6 ranges', () => {
  allowed(['2001:db8::/32'], '2001:db8:1:2:3:4:5:6');
  refused(['2001:db8::/32'], '2001:db9::1');
  allowed(['2001:DB8::1/128'], '2001:0db8:0:0:0:0:0:1');
  refused(['2001:db8::1/128'], '2001:db8::2');
  allowed(['2001:db8:0:4000::/50'], '2001:db8:0:7fff::1');
  refused(['2001:db8:0:4000::/50'], '2001:db8:0:8000::1');
  allowed(['::1/128'], '::1');
});

test('a range for all addresses covers only its own IP version', () => {
  allowed(['0.0.0.0/0'], '192.0.2.1');
  refused(['0.0.0.0/0'], '2001:db8::1');
  allowed(['::/0'], '2001:db8::1');
  refused(['::/0'], '192.0.2.1');
});

test('a configuration without usable ranges is an error', () => {
  for (const ranges of [undefined, null, '203.0.113.7/32', []]) {
    assert.throws(() => viewerAllowListCode(ranges), /Set access\.allowedCidrs/);
  }
  for (const range of ['203.0.113.7', '203.0.113.7/33', '203.0.113/24', '2001:db8::/129', '::ffff:192.0.2.1/128', 'office', 7]) {
    assert.throws(() => viewerAllowListCode([range]), /not IPv4 or IPv6 ranges/, String(range));
  }
});
