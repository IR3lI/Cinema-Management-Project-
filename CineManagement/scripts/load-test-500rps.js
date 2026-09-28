// NFR-PERF-02 & NFR-PERF-05 Load Test Script (k6)
// Chạy thử: k6 run -e BASE_URL=https://localhost -e SHOWTIME_ID=1 scripts/load-test-500rps.js
import http from 'k6/http';
import { check } from 'k6';

export const options = {
  scenarios: {
    high_throughput_lookup: {
      executor: 'constant-arrival-rate',
      rate: 500, // NFR-PERF-05: Tối thiểu 500 requests/sec
      timeUnit: '1s',
      duration: '30s',
      preAllocatedVUs: 100,
      maxVUs: 600,
    },
  },
  thresholds: {
    http_req_duration: ['p(95)<200'], // NFR-PERF-02: p95 <= 200 ms
    http_req_failed: ['rate<0.01'],
  },
};

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5000';
const SHOWTIME_ID = __ENV.SHOWTIME_ID || '1';

export default function () {
  const res = http.get(`${BASE_URL}/api/bookings/showtimes/${SHOWTIME_ID}/seats`);
  check(res, {
    'status is 200': (r) => r.status === 200,
    'response <= 200ms': (r) => r.timings.duration <= 200,
  });
}
