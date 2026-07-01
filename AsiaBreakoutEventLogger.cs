using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using ATAS.Indicators;

namespace ATAS.Indicators.UserDefined
{
    // ============================================================
    // ASIA BREAKOUT EVENT LOGGER  (для V1.5)
    // ============================================================
    // НЕ торговый индикатор. Логирует КАЖДЫЙ ПЕРВЫЙ за день брейкаут
    // Asia-уровня (close за уровнем) в ОБЕ стороны, с ВЫКЛЮЧЕННЫМИ
    // фильтрами (ATR / объём / close-position / диапазон / LongOnly),
    // плюс исход вперёд. Все значения фильтров пишутся как фичи —
    // их вес меряется в Python без selection bias.
    //
    // Геометрия = как в V1.5:
    //   entry = close брейкаут-свечи
    //   SL    = противоположная сторона Asia-range
    //           (AsiaLow для лонга, AsiaHigh для шорта)
    //   oneR  = |entry - SL|  (≈ полный диапазон)
    //   TP в V1.5 = AsiaHigh + range ≈ entry + 1R, поэтому исход
    //   меряем симметричным барьером +1R / -1R -> почти точная
    //   копия реального TP/SL стратегии.
    //
    // Outcome: WIN (+1R раньше -1R) / LOSS / TIMEOUT / OPEN.
    // Внутрибарно — пессимистично (при касании обоих первым -1R).
    //
    // ЗАПУСК: один раз на ПРОГРУЖЕННОЙ истории, на том же
    // инструменте/ТФ, что и V1.5. Файл усекается на OnRecalculate.
    // ============================================================
    [DisplayName("Asia Breakout Event Logger")]
    public class AsiaBreakoutEventLogger : Indicator
    {
        #region INPUTS
        [Display(Name = "Asia Start Hour (UTC)", GroupName = "1. Asia Session")]
        public int AsiaStartHour { get; set; } = 0;
        [Display(Name = "Asia End Hour (UTC)", GroupName = "1. Asia Session")]
        public int AsiaEndHour { get; set; } = 7;

        // Окно сканирования = окно торговли V1.5 (7-16). Расширь, чтобы
        // проверить, не подогнано ли само окно.
        [Display(Name = "Scan Start Hour (UTC)", GroupName = "2. Scan Window")]
        public int ScanStartHour { get; set; } = 7;
        [Display(Name = "Scan End Hour (UTC)", GroupName = "2. Scan Window")]
        public int ScanEndHour { get; set; } = 16;

        // Полосы — только как фичи (фильтрами НЕ режем).
        [Display(Name = "Range Band Min (feature)", GroupName = "3. Feature bands")]
        public decimal RangeBandMin { get; set; } = 300m;
        [Display(Name = "Range Band Max (feature)", GroupName = "3. Feature bands")]
        public decimal RangeBandMax { get; set; } = 1500m;
        [Display(Name = "ATR Period", GroupName = "3. Feature bands")]
        public int AtrPeriod { get; set; } = 20;
        [Display(Name = "ATR Band Min (feature)", GroupName = "3. Feature bands")]
        public decimal AtrBandMin { get; set; } = 200m;
        [Display(Name = "ATR Band Max (feature)", GroupName = "3. Feature bands")]
        public decimal AtrBandMax { get; set; } = 3000m;
        [Display(Name = "Volume Lookback", GroupName = "3. Feature bands")]
        public int VolLookback { get; set; } = 20;

        [Display(Name = "Horizon Bars", GroupName = "4. Outcome",
                 Description = "Сколько баров ждём разрешения барьера. Брейкаут с широким стопом резолвится дольше — ставь щедро.")]
        public int HorizonBars { get; set; } = 200;

        [Display(Name = "Log File Path", GroupName = "5. Logging")]
        public string LogFilePath { get; set; } = "C:\\ATAS\\Logs\\AsiaBreakout_Events.csv";
        #endregion

        #region NESTED
        private sealed class Candidate
        {
            public int Id, EntryBar, Hour, BarsSinceAsiaEnd, BarsToResolve;
            public DateTime EntryTime, Day;
            public string Dir;
            public decimal AsiaHigh, AsiaLow, AsiaRange, Atr, VolRatio, ClosePos, BreakoutDistPct;
            public decimal Entry, SL, OneR, MfeR, MaeR;
            public bool Decided;
            public string Outcome;
        }
        #endregion

        #region SERIES
        private readonly ValueDataSeries _dummy = new ValueDataSeries("x") { ShowZeroValue = false };
        #endregion

        #region STATE
        [Browsable(false)] private DateTime _currentDay = DateTime.MinValue;
        [Browsable(false)] private decimal _asiaHigh = 0;
        [Browsable(false)] private decimal _asiaLow = decimal.MaxValue;
        [Browsable(false)] private bool _asiaComplete = false;
        [Browsable(false)] private int _asiaEndBar = 0;
        [Browsable(false)] private bool _brokeHighToday = false;
        [Browsable(false)] private bool _brokeLowToday = false;

        [Browsable(false)] private int _lastProcessedBar = -1;
        [Browsable(false)] private bool _logInitialized = false;
        [Browsable(false)] private int _counter = 0;
        [Browsable(false)] private readonly List<Candidate> _open = new List<Candidate>();
        #endregion

        #region CTOR
        public AsiaBreakoutEventLogger() : base(true)
        {
            DenyToChangePanel = true;
            DataSeries[0] = _dummy;
        }
        #endregion

        #region RESET
        protected override void OnRecalculate()
        {
            _currentDay = DateTime.MinValue;
            _asiaHigh = 0; _asiaLow = decimal.MaxValue;
            _asiaComplete = false; _asiaEndBar = 0;
            _brokeHighToday = false; _brokeLowToday = false;
            _lastProcessedBar = -1; _counter = 0;
            _open.Clear();
            _logInitialized = false;
            TruncateLog();
        }
        #endregion

        #region INDICATORS (как в V1.5)
        private decimal CalculateATR(int bar, int period)
        {
            if (bar < period + 2) return 0;
            decimal sum = 0;
            for (int i = 0; i < period; i++)
            {
                var cur = GetCandle(bar - i);
                var prev = GetCandle(bar - i - 1);
                if (cur == null || prev == null) return 0;
                sum += Math.Max(cur.High - cur.Low,
                       Math.Max(Math.Abs(cur.High - prev.Close), Math.Abs(cur.Low - prev.Close)));
            }
            return sum / period;
        }

        private decimal GetAverageVolume(int bar, int lookback)
        {
            decimal sum = 0; int count = 0;
            for (int i = 1; i <= lookback; i++)
            {
                var c = GetCandle(bar - i);
                if (c != null) { sum += c.Volume; count++; }
            }
            return count > 0 ? sum / count : 0;
        }
        #endregion

        #region MAIN
        protected override void OnCalculate(int bar, decimal value)
        {
            if (bar < Math.Max(AtrPeriod, VolLookback) + 5) return;
            if (bar == CurrentBar - 1) return;
            if (bar <= _lastProcessedBar) return;
            _lastProcessedBar = bar;

            var c = GetCandle(bar);
            if (c == null || c.Time == DateTime.MinValue) return;

            DateTime t = c.Time.ToUniversalTime();
            int hour = t.Hour;
            DateTime day = t.Date;

            if (day != _currentDay)
            {
                _currentDay = day;
                _asiaHigh = 0; _asiaLow = decimal.MaxValue;
                _asiaComplete = false;
                _brokeHighToday = false; _brokeLowToday = false;
            }

            // 1) продвигаем исходы открытых кандидатов
            ResolveOpen(bar, c);

            // 2) накопление Asia-диапазона
            if (hour >= AsiaStartHour && hour < AsiaEndHour)
            {
                if (c.High > _asiaHigh) _asiaHigh = c.High;
                if (c.Low < _asiaLow) _asiaLow = c.Low;
                return;
            }
            if (hour >= AsiaEndHour && !_asiaComplete)
            {
                _asiaComplete = true;
                _asiaEndBar = bar;
            }

            // 3) детекция брейкаутов (ФИЛЬТРЫ ВЫКЛ), первый за день в каждую сторону
            if (!_asiaComplete) return;
            if (hour < ScanStartHour || hour >= ScanEndHour) return;
            if (_asiaLow == decimal.MaxValue || _asiaHigh == 0) return;

            decimal asiaRange = _asiaHigh - _asiaLow;
            if (asiaRange <= 0) return;

            decimal close = c.Close;
            bool breakoutLong = close > _asiaHigh;
            bool breakoutShort = close < _asiaLow;

            if (breakoutLong && !_brokeHighToday)
            {
                _brokeHighToday = true;
                AddCandidate("LONG", bar, t, day, asiaRange, c, hour);
            }
            if (breakoutShort && !_brokeLowToday)
            {
                _brokeLowToday = true;
                AddCandidate("SHORT", bar, t, day, asiaRange, c, hour);
            }
        }
        #endregion

        #region CANDIDATE BUILD
        private void AddCandidate(string dir, int bar, DateTime t, DateTime day,
                                  decimal asiaRange, IndicatorCandle c, int hour)
        {
            decimal high = c.High, low = c.Low, close = c.Close;
            decimal candleRange = high - low;
            if (candleRange <= 0) return;

            decimal entry = close;
            decimal sl = (dir == "LONG") ? _asiaLow : _asiaHigh;
            decimal oneR = Math.Abs(entry - sl);
            if (oneR <= 0) return;

            decimal atr = CalculateATR(bar, AtrPeriod);
            decimal avgVol = GetAverageVolume(bar, VolLookback);
            decimal volRatio = avgVol > 0 ? c.Volume / avgVol : 0m;
            decimal closePos = (close - low) / candleRange;
            decimal breakoutDistPct = (dir == "LONG")
                ? (close - _asiaHigh) / asiaRange
                : (_asiaLow - close) / asiaRange;

            _counter++;
            _open.Add(new Candidate
            {
                Id = _counter,
                EntryBar = bar,
                EntryTime = t,
                Day = day,
                Dir = dir,
                AsiaHigh = _asiaHigh,
                AsiaLow = _asiaLow,
                AsiaRange = asiaRange,
                Atr = atr,
                VolRatio = volRatio,
                ClosePos = closePos,
                BreakoutDistPct = breakoutDistPct,
                Hour = hour,
                BarsSinceAsiaEnd = bar - _asiaEndBar,
                Entry = entry,
                SL = sl,
                OneR = oneR,
                MfeR = 0,
                MaeR = 0,
                Decided = false,
                Outcome = "OPEN",
                BarsToResolve = 0
            });
        }
        #endregion

        #region OUTCOME RESOLUTION
        private void ResolveOpen(int bar, IndicatorCandle c)
        {
            if (_open.Count == 0) return;
            decimal high = c.High, low = c.Low;

            for (int i = _open.Count - 1; i >= 0; i--)
            {
                var k = _open[i];
                if (bar <= k.EntryBar) continue;

                decimal favR, advR;
                if (k.Dir == "LONG")
                {
                    favR = (high - k.Entry) / k.OneR;
                    advR = (k.Entry - low) / k.OneR;
                }
                else
                {
                    favR = (k.Entry - low) / k.OneR;
                    advR = (high - k.Entry) / k.OneR;
                }

                if (favR > k.MfeR) k.MfeR = favR;
                if (advR > k.MaeR) k.MaeR = advR;

                if (advR >= 1m) { k.Outcome = "LOSS"; k.Decided = true; }
                else if (favR >= 1m) { k.Outcome = "WIN"; k.Decided = true; }
                else if (bar - k.EntryBar >= HorizonBars) { k.Outcome = "TIMEOUT"; k.Decided = true; }

                if (k.Decided)
                {
                    k.BarsToResolve = bar - k.EntryBar;
                    WriteRow(k);
                    _open.RemoveAt(i);
                }
            }
        }
        #endregion

        #region LOGGING
        private void TruncateLog()
        {
            try
            {
                var dir = Path.GetDirectoryName(LogFilePath) ?? Environment.CurrentDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(LogFilePath,
                    "Id,EntryTime,Day,Dir,AsiaHigh,AsiaLow,AsiaRange,RangeInBand,Atr,AtrInBand," +
                    "VolRatio,ClosePos,BreakoutDistPct,Hour,BarsSinceAsiaEnd,Entry,SL,OneR," +
                    "Outcome,Win,MfeR,MaeR,BarsToResolve\n",
                    System.Text.Encoding.UTF8);
                _logInitialized = true;
            }
            catch { _logInitialized = false; }
        }

        private void WriteRow(Candidate k)
        {
            if (!_logInitialized) TruncateLog();
            if (!_logInitialized) return;
            try
            {
                var inv = CultureInfo.InvariantCulture;
                int rangeInBand = (k.AsiaRange >= RangeBandMin && k.AsiaRange <= RangeBandMax) ? 1 : 0;
                int atrInBand = (k.Atr >= AtrBandMin && k.Atr <= AtrBandMax) ? 1 : 0;
                int win = k.Outcome == "WIN" ? 1 : (k.Outcome == "LOSS" ? 0 : -1);
                string line = string.Format(inv,
                    "{0},{1:yyyy-MM-dd HH:mm},{2:yyyy-MM-dd},{3},{4:F2},{5:F2},{6:F2},{7},{8:F2},{9}," +
                    "{10:F3},{11:F4},{12:F4},{13},{14},{15:F2},{16:F2},{17:F2}," +
                    "{18},{19},{20:F3},{21:F3},{22}\n",
                    k.Id, k.EntryTime, k.Day, k.Dir,
                    k.AsiaHigh, k.AsiaLow, k.AsiaRange, rangeInBand, k.Atr, atrInBand,
                    k.VolRatio, k.ClosePos, k.BreakoutDistPct, k.Hour, k.BarsSinceAsiaEnd,
                    k.Entry, k.SL, k.OneR,
                    k.Outcome, win, k.MfeR, k.MaeR, k.BarsToResolve);
                File.AppendAllText(LogFilePath, line, System.Text.Encoding.UTF8);
            }
            catch { }
        }
        #endregion
    }
}
