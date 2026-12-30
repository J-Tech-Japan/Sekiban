import { isIP } from 'net';

// Runs in CloudFront Functions (JavaScript runtime 2.0). Keep it free of Node.js APIs.
const source = `
const ranges = __RANGES__;

function toBits(ip) {
  if (ip.indexOf(':') < 0) {
    return ip.split('.').map(part => Number(part).toString(2).padStart(8, '0')).join('');
  }
  const halves = ip.split('::').map(half => half === '' ? [] : half.split(':'));
  const tail = halves.length > 1 ? halves[1] : [];
  const zeros = new Array(8 - halves[0].length - tail.length).fill('0');
  return halves[0].concat(zeros, tail).map(group => parseInt(group, 16).toString(2).padStart(16, '0')).join('');
}

function isAllowed(ip) {
  const viewer = toBits(ip);
  return ranges.some(range => {
    const parts = range.split('/');
    const network = toBits(parts[0]);
    const length = Number(parts[1]);
    return network.length === viewer.length && network.slice(0, length) === viewer.slice(0, length);
  });
}

function handler(event) {
  return isAllowed(event.viewer.ip) ? event.request : { statusCode: 403, statusDescription: 'Forbidden' };
}
`;

const isRange = (range: unknown): range is string => {
  if (typeof range !== 'string') {
    return false;
  }
  const match = /^([0-9a-fA-F:.]+)\/(\d{1,3})$/.exec(range);
  const version = match ? isIP(match[1]) : 0;
  // An IPv4 address inside an IPv6 address (::ffff:192.0.2.1) is not supported.
  return match !== null && version !== 0 && !(version === 6 && match[1].includes('.'))
    && Number(match[2]) <= (version === 4 ? 32 : 128);
};

/** The code of a CloudFront function that answers 403 to every address outside the ranges. */
export function viewerAllowListCode(ranges: unknown): string {
  if (!Array.isArray(ranges) || ranges.length === 0) {
    throw new Error(
      'Set access.allowedCidrs in the configuration to the address ranges that may use the application, for example ["203.0.113.7/32"]. '
      + 'The application has no login: everybody who reaches it can act as every user.');
  }
  const wrong = ranges.filter(range => !isRange(range));
  if (wrong.length > 0) {
    throw new Error(`access.allowedCidrs has values that are not IPv4 or IPv6 ranges: ${wrong.map(range => JSON.stringify(range)).join(', ')}`);
  }
  return source.replace('__RANGES__', JSON.stringify(ranges)).trim();
}
