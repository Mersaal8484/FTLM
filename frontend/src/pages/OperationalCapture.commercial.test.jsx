import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { afterEach, expect, test, vi } from 'vitest';

vi.mock('../api/client', () => ({ default: { get: vi.fn(), post: vi.fn() } }));
vi.mock('../hooks/useCommercialMode', () => ({ default: vi.fn() }));

import client from '../api/client';
import useCommercialMode from '../hooks/useCommercialMode';
import OperationalCapture from './OperationalCapture';

const site = {
  subStationId: 1,
  timeZone: 'Asia/Aden',
  generators: [{ id: 11, name: 'Selected generator', code: 'G-01' }, { id: 12, name: 'Other generator' }],
  feeders: [{ id: 21, name: 'Feeder 1', meterMultiplier: 1 }],
  tanks: [{ id: 31, name: 'Daily tank' }],
  meters: [],
};

function mockRequests() {
  client.get.mockImplementation(async (url, config) => {
    if (url === '/api/operational-captures/references') return { data: [site] };
    if (url === '/api/operational-captures/previous-readings') {
      return {
        data: {
          readings: [],
          tankReadings: [{ fuelTankId: 31, liquidLevelCm: 50, computedLitres: 500, capturedAtUtc: '2026-01-01T00:00:00Z', openingLitres: 500, transferInLitres: 100 }],
          tankBalances: [{ fuelTankId: 31, openingLitres: 500, transferInLitres: 100 }],
        },
      };
    }
    if (url === '/api/fuel-tanks') return { data: [{ id: 31, name: 'Daily tank', tankRole: 2, generatorId: 11, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 }] };
    if (url === '/api/fuel-tanks/31/level-to-litres') {
      const cm = Number(config?.params?.cm);
      return { data: { tankId: 31, liquidLevelCm: cm, litres: cm * 10, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 } };
    }
    return { data: [] };
  });
}

afterEach(() => {
  vi.resetAllMocks();
  vi.unstubAllGlobals();
});

test('hourly generator capture includes only operational inputs and hides the add strip', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  render(<MemoryRouter initialEntries={['/operations/capture?kind=hourly-generator&generatorId=11']}><OperationalCapture /></MemoryRouter>);

  expect(await screen.findByText('Selected generator')).toBeInTheDocument();
  expect(screen.queryByText('Other generator')).not.toBeInTheDocument();
  expect(screen.getAllByRole('spinbutton')).toHaveLength(6);
  expect(document.querySelector('.capture-adds')).toBeNull();
});

test('daily generator capture contains energy, running-hours, and daily-tank inputs', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  expect(await screen.findByText('Selected generator')).toBeInTheDocument();
  expect(screen.getByText(/Daily tank/)).toBeInTheDocument();
  expect(screen.getAllByRole('spinbutton')).toHaveLength(3);
  expect(document.querySelector('.capture-adds')).toBeNull();
});

test('offers only the oils configured for the selected generator on end-of-day capture', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  const references = {
    ...site,
    generators: [{
      ...site.generators[0],
      oilOptions: [
        { oilId: 41, oilName: '15W-40', currentStock: 75 },
        { oilId: 42, oilName: '20W-50', currentStock: 30 },
      ],
    }, site.generators[1]],
  };
  client.get.mockImplementation(async (url, config) => {
    if (url === '/api/operational-captures/references') return { data: [references] };
    if (url === '/api/operational-captures/previous-readings') return { data: { readings: [], tankReadings: [], tankBalances: [] } };
    if (url === '/api/fuel-tanks') return { data: [{ id: 31, name: 'Daily tank', tankRole: 2, generatorId: 11, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 }] };
    if (url === '/api/fuel-tanks/31/level-to-litres') return { data: { tankId: 31, liquidLevelCm: Number(config?.params?.cm), litres: 0, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 } };
    return { data: [] };
  });

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  const oilType = await screen.findByLabelText(/Oil type|نوع الزيت/i);
  expect(screen.getByRole('option', { name: /15W-40/ })).toBeInTheDocument();
  expect(screen.getByRole('option', { name: /20W-50/ })).toBeInTheDocument();
  fireEvent.change(oilType, { target: { value: '42' } });
  expect(oilType).toHaveValue('42');
});

test('submits the generator, its daily tank, counters, and pending oil top-up together', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  const references = {
    ...site,
    generators: [{
      ...site.generators[0],
      oilOptions: [{ oilId: 42, oilName: '20W-50', currentStock: 500 }],
    }, site.generators[1]],
  };
  client.get.mockImplementation(async (url, config) => {
    if (url === '/api/operational-captures/references') return { data: [references] };
    if (url === '/api/operational-captures/previous-readings') return { data: { readings: [], tankReadings: [], tankBalances: [] } };
    if (url === '/api/fuel-tanks') return { data: [{ id: 31, name: 'Daily tank', tankRole: 2, generatorId: 11, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 }] };
    if (url === '/api/fuel-tanks/31/level-to-litres') return { data: { tankId: 31, liquidLevelCm: Number(config?.params?.cm), litres: Number(config?.params?.cm) * 10, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 } };
    return { data: [] };
  });
  client.post.mockResolvedValue({ data: {} });

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  fireEvent.change(await screen.findByLabelText(/Energy counter|عداد الطاقة/i), { target: { value: '6000' } });
  fireEvent.change(screen.getByLabelText(/Running-hours counter|عداد ساعات التشغيل/i), { target: { value: '520' } });
  fireEvent.change(screen.getByLabelText(/Daily tank level \(cm\)|مستوى الخزان اليومي \(سم\)/i), { target: { value: '30' } });
  fireEvent.change(screen.getByLabelText(/Oil type|نوع الزيت/i), { target: { value: '42' } });
  fireEvent.change(screen.getByLabelText(/Oil top-up|Oil added|إضافة زيت للمولد/i), { target: { value: '20' } });

  fireEvent.click(screen.getByRole('button', { name: /Submit|إرسال/i }));

  await waitFor(() => expect(client.post).toHaveBeenCalledWith('/api/operational-captures', expect.objectContaining({
    generatorReadings: [expect.objectContaining({ generatorId: 11, oilId: 42, oilAddedLitres: 20 })],
    tankLevelReadings: [expect.objectContaining({ fuelTankId: 31, liquidLevelCm: 30 })],
    meterReadings: expect.arrayContaining([
      expect.objectContaining({ subjectType: 0, subjectId: 11, rawValue: 6000, kind: 1 }),
      expect.objectContaining({ subjectType: 1, subjectId: 11, rawValue: 520, kind: 1 }),
    ]),
  })));
});

test('blocks a commercial end-of-day submission until the daily tank level is entered', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  vi.stubGlobal('alert', vi.fn());

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  fireEvent.change(await screen.findByLabelText(/Energy counter|عداد الطاقة/i), { target: { value: '6000' } });
  fireEvent.change(screen.getByLabelText(/Running-hours counter|عداد ساعات التشغيل/i), { target: { value: '520' } });
  fireEvent.click(screen.getByRole('button', { name: /Submit|إرسال/i }));

  expect(client.post).not.toHaveBeenCalledWith('/api/operational-captures', expect.anything());
});

test('submits zero oil addition without requiring an oil type', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  client.post.mockResolvedValue({ data: {} });

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  fireEvent.change(await screen.findByLabelText(/Energy counter|عداد الطاقة/i), { target: { value: '6000' } });
  fireEvent.change(screen.getByLabelText(/Running-hours counter|عداد ساعات التشغيل/i), { target: { value: '520' } });
  fireEvent.change(screen.getByLabelText(/Daily tank level \(cm\)|مستوى الخزان اليومي \(سم\)/i), { target: { value: '30' } });
  fireEvent.click(screen.getByRole('button', { name: /Submit|إرسال/i }));

  await waitFor(() => expect(client.post).toHaveBeenCalledWith('/api/operational-captures', expect.objectContaining({
    generatorReadings: [expect.objectContaining({ generatorId: 11, oilId: null, oilAddedLitres: 0 })],
  })));
});

test('shows clear message and back link when hourly generatorId is unknown or non-numeric', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  render(<MemoryRouter initialEntries={['/operations/capture?kind=hourly-generator&generatorId=invalid']}><OperationalCapture /></MemoryRouter>);

  expect(await screen.findByText(/Unknown generator|مولد غير معروف/i)).toBeInTheDocument();
  expect(screen.getByRole('link', { name: /Back to operations|العودة إلى التشغيل/i })).toHaveAttribute('href', '/operations/capture');
});

test('daily tank cm input calls backend conversion endpoint, shows litres + diff + preview consumption, and blocks out-of-range submit', async () => {
  const alertMock = vi.fn();
  vi.stubGlobal('alert', alertMock);
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  const levelInput = await screen.findByLabelText(/Daily tank level \(cm\)|مستوى الخزان اليومي \(سم\)/i);
  expect(levelInput).toHaveAttribute('min', '0');
  expect(levelInput).toHaveAttribute('step', 'any');
  expect(levelInput).toBeRequired();

  fireEvent.change(levelInput, { target: { value: '42' } });

  await waitFor(() => {
    expect(client.get).toHaveBeenCalledWith('/api/fuel-tanks/31/level-to-litres', { params: { cm: 42 } });
  });
  expect(await screen.findByText(/≈ 420 L/)).toBeInTheDocument();
  expect(screen.getByText(/1 cm = 10 L|1 سم = 10 L/)).toBeInTheDocument();
  expect(screen.getByText(/50 cm · 500 L/)).toBeInTheDocument();
  expect(screen.getByText(/-8 cm · -80 L/)).toBeInTheDocument();
  // Daily preview: opening 500 + transferIn 100 - closing 420 = 180 L
  expect(screen.getByText(/Closing tank stock: 420 L|رصيد الإقفال: 420 L/i)).toBeInTheDocument();
  expect(screen.getByText(/180 L/)).toBeInTheDocument();

  // Out-of-range input (> 100 cm) shows clear error and prevents POST submit
  fireEvent.change(levelInput, { target: { value: '120' } });
  expect(await screen.findByText(/between 0 and 100|بين 0 و 100/i)).toBeInTheDocument();

  const submitBtn = screen.getByRole('button', { name: /Submit|إرسال/i });
  fireEvent.click(submitBtn);
  expect(client.post).not.toHaveBeenCalled();
  expect(alertMock).toHaveBeenCalled();
  vi.unstubAllGlobals();
});

test('surfaces readable InvalidOperationException and ArgumentOutOfRangeException messages from level-to-litres in UI', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  client.get.mockImplementation(async (url, config) => {
    if (url === '/api/operational-captures/references') return { data: [site] };
    if (url === '/api/operational-captures/previous-readings') return { data: { readings: [], tankReadings: [], tankBalances: [] } };
    if (url === '/api/fuel-tanks') return { data: [{ id: 31, name: 'Daily tank', tankRole: 2, generatorId: 11 }] };
    if (url === '/api/fuel-tanks/31/level-to-litres') {
      const cm = Number(config?.params?.cm);
      if (cm === 15) {
        throw { response: { status: 400, data: { title: 'Bad Request', detail: 'Tank must be calibrated before converting levels.' } } };
      }
      throw { response: { status: 400, data: { title: 'Bad Request', detail: "Liquid level must be between 0 and 100 cm. (Parameter 'cm')" } } };
    }
    return { data: [] };
  });

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  const levelInput = await screen.findByLabelText(/Daily tank level \(cm\)|مستوى الخزان اليومي \(سم\)/i);
  fireEvent.change(levelInput, { target: { value: '15' } });
  expect(await screen.findByText('Tank must be calibrated before converting levels.')).toBeInTheDocument();

  fireEvent.change(levelInput, { target: { value: '120' } });
  expect(await screen.findByText('Liquid level must be between 0 and 100 cm.')).toBeInTheDocument();
});

test('uses controller and meter baselines for hint, lower-value reset warning, and first daily closing difference', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  client.get.mockImplementation(async (url) => {
    if (url === '/api/operational-captures/references') return { data: [site] };
    if (url === '/api/operational-captures/previous-readings') {
      return {
        data: {
          readings: [
            {
              subjectType: 0,
              subjectId: 11,
              latestAny: { rawValue: 5000, multiplierSnapshot: 1, capturedAtUtc: '2026-01-01T00:00:00Z', kind: 0, status: 2, isMeterReset: false, source: 'Controller' },
              latestOfficialDailyClosing: { rawValue: 5000, multiplierSnapshot: 1, capturedAtUtc: '2026-01-01T00:00:00Z', kind: 0, status: 2, isMeterReset: false, source: 'Controller' },
              recentAverageDelta: null,
            },
            {
              subjectType: 1,
              subjectId: 11,
              latestAny: null,
              latestOfficialDailyClosing: null,
              recentAverageDelta: null,
            },
            {
              subjectType: 2,
              subjectId: 21,
              latestAny: { rawValue: 400, multiplierSnapshot: 1, capturedAtUtc: '2026-01-01T00:00:00Z', kind: 0, status: 2, isMeterReset: false, source: 'MeterInitial' },
              latestOfficialDailyClosing: { rawValue: 400, multiplierSnapshot: 1, capturedAtUtc: '2026-01-01T00:00:00Z', kind: 0, status: 2, isMeterReset: false, source: 'MeterInitial' },
              recentAverageDelta: null,
            },
          ],
          tankReadings: [],
          tankBalances: [],
        },
      };
    }
    if (url === '/api/fuel-tanks') return { data: [{ id: 31, name: 'Daily tank', tankRole: 2, generatorId: 11, maxLevelCm: 100 }] };
    return { data: [] };
  });

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}><OperationalCapture /></MemoryRouter>);

  expect(await screen.findByText(/5,000 \((من شاشة المولد|from generator screen)\)/)).toBeInTheDocument();

  const spinbuttons = screen.getAllByRole('spinbutton');
  // spinbuttons[0] = energyRaw; enter closing 5250 -> difference 250; then lower 4900 -> triggers reset warning
  fireEvent.change(spinbuttons[0], { target: { value: '5250' } });
  expect(screen.getByText(/250/)).toBeInTheDocument();

  fireEvent.change(spinbuttons[0], { target: { value: '4900' } });
  expect(await screen.findByRole('checkbox', { name: /إعادة ضبط العداد|Meter reset/i })).toBeInTheDocument();
});

test('shows meter setup source label on feeder baseline and fallback when no baseline exists', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  client.get.mockImplementation(async (url) => {
    if (url === '/api/operational-captures/references') {
      return {
        data: [{
          ...site,
          feeders: [{ id: 21, name: 'Feeder 1', meterMultiplier: 1 }, { id: 22, name: 'Feeder 2', meterMultiplier: 1 }],
        }],
      };
    }
    if (url === '/api/operational-captures/previous-readings') {
      return {
        data: {
          readings: [
            {
              subjectType: 2,
              subjectId: 21,
              latestAny: { rawValue: 400, multiplierSnapshot: 1, capturedAtUtc: '2026-01-01T00:00:00Z', kind: 0, status: 2, isMeterReset: false, source: 'MeterInitial' },
              latestOfficialDailyClosing: { rawValue: 400, multiplierSnapshot: 1, capturedAtUtc: '2026-01-01T00:00:00Z', kind: 0, status: 2, isMeterReset: false, source: 'MeterInitial' },
              recentAverageDelta: null,
            },
            {
              subjectType: 2,
              subjectId: 22,
              latestAny: null,
              latestOfficialDailyClosing: null,
              recentAverageDelta: null,
            },
          ],
          tankReadings: [],
          tankBalances: [],
        },
      };
    }
    return { data: [] };
  });

  render(<MemoryRouter initialEntries={['/operations/capture?kind=daily-feeders']}><OperationalCapture /></MemoryRouter>);

  expect(await screen.findByText(/400 \((من تهيئة العداد|from meter setup)\)/)).toBeInTheDocument();
  expect(screen.getAllByText(/لا توجد قراءة سابقة|No previous reading/i).length).toBeGreaterThanOrEqual(1);
});

test('daily-generator uploads separate photos for generator screen and daily tank level, sets isRunning false, and surfaces rejected lines', async () => {
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  mockRequests();
  const alertMock = vi.fn();
  vi.stubGlobal('alert', alertMock);
  vi.stubGlobal('createImageBitmap', vi.fn(async () => ({ width: 100, height: 100 })));
  const origCreateObjectUrl = URL.createObjectURL;
  URL.createObjectURL = vi.fn(() => 'blob:mock');
  const ctxSpy = vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue({
    drawImage: vi.fn(),
    fillRect: vi.fn(),
    fillText: vi.fn(),
    measureText: () => ({ width: 10 }),
  });
  const blobSpy = vi.spyOn(HTMLCanvasElement.prototype, 'toBlob').mockImplementation((cb) => cb(new Blob(['img'], { type: 'image/jpeg' })));
  let uploadCount = 0;
  client.post.mockImplementation(async (url) => {
    if (url === '/api/attachments') {
      uploadCount += 1;
      return { data: { id: uploadCount === 1 ? 88 : 77 } };
    }
    return {
      data: {
        lines: [{ outcome: 'rejected', reason: 'Sample server rejection' }],
      },
    };
  });

  const { container } = render(
    <MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}>
      <OperationalCapture />
    </MemoryRouter>,
  );

  fireEvent.change(await screen.findByLabelText(/Daily tank level \(cm\)|مستوى الخزان اليومي \(سم\)/i), { target: { value: '30' } });
  const fileInputs = container.querySelectorAll('input[type="file"]');
  expect(fileInputs).toHaveLength(2);
  fireEvent.change(fileInputs[0], { target: { files: [new File(['img1'], 'tank.jpg', { type: 'image/jpeg' })] } });
  await screen.findByText(/Photo ready|الصورة جاهزة/i);
  fireEvent.change(fileInputs[1], { target: { files: [new File(['img2'], 'gen.jpg', { type: 'image/jpeg' })] } });
  await waitFor(() => expect(screen.getAllByText(/Photo ready|الصورة جاهزة/i)).toHaveLength(2));

  fireEvent.click(screen.getByRole('button', { name: /Submit|إرسال/i }));

  await waitFor(() => expect(client.post).toHaveBeenCalledWith('/api/operational-captures', expect.objectContaining({
    generatorReadings: [expect.objectContaining({ generatorId: 11, isRunning: false, photoAttachmentIds: [77] })],
    tankLevelReadings: [expect.objectContaining({ fuelTankId: 31, liquidLevelCm: 30, photoAttachmentIds: [88] })],
  })));
  await waitFor(() => expect(alertMock).toHaveBeenCalledWith(expect.stringContaining('Sample server rejection')));
  ctxSpy.mockRestore();
  blobSpy.mockRestore();
  URL.createObjectURL = origCreateObjectUrl;
});

test('locks daily closing when today is pending, unlocks for a different date, and never locks hourly capture', async () => {
  const today = new Date().toISOString().slice(0, 10);
  useCommercialMode.mockReturnValue({ isCommercial: true, isCommercialMode: true, modeResolved: true });
  client.get.mockImplementation(async (url) => {
    if (url === '/api/operational-captures/references') return { data: [site] };
    if (url === '/api/operational-captures/previous-readings') {
      return {
        data: {
          readings: [],
          tankReadings: [],
          tankBalances: [],
          dailyClosingStatuses: [{ subjectType: 0, subjectId: 11, businessDate: today, status: 0 }],
        },
      };
    }
    if (url === '/api/fuel-tanks') return { data: [{ id: 31, name: 'Daily tank', tankRole: 2, generatorId: 11, maxLevelCm: 100, calibrationMode: 1, litresPerCm: 10 }] };
    return { data: [] };
  });

  const { container, unmount } = render(
    <MemoryRouter initialEntries={['/operations/capture?kind=daily-generator&generatorId=11&tankId=31']}>
      <OperationalCapture />
    </MemoryRouter>,
  );

  expect(await screen.findByRole('alert')).toHaveTextContent(/pending review|بانتظار الاعتماد/i);
  expect(screen.getByRole('button', { name: /Submit|إرسال/i })).toBeDisabled();

  const dateInput = container.querySelector('input[type="date"]');
  fireEvent.change(dateInput, { target: { value: '2026-01-15' } });
  await waitFor(() => expect(screen.queryByRole('alert')).toBeNull());
  expect(screen.getByRole('button', { name: /Submit|إرسال/i })).not.toBeDisabled();

  unmount();

  render(
    <MemoryRouter initialEntries={['/operations/capture?kind=hourly-generator&generatorId=11']}>
      <OperationalCapture />
    </MemoryRouter>,
  );

  expect(await screen.findByText('Selected generator')).toBeInTheDocument();
  expect(screen.queryByRole('alert')).toBeNull();
  expect(screen.getByRole('button', { name: /Submit|إرسال/i })).not.toBeDisabled();
});
