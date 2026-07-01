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
    // ASIA BOF EVENT LOGGER  (BTC M15)
    // ============================================================
    // Назначение: НЕ торговый индикатор, а инструмент исследования.
    // Логирует КАЖДОЕ событие "пробой Asia-уровня -> возврат внутрь"
    // с ВЫКЛЮЧЕННЫМИ фильтрами и без лимита "1 сделка в день",
    // плюс посчитанный ВПЕРЁД исход. Это убирает selection bias:
    // в Python каждый фильтр становится колонкой-фичей, а не условием.
    //
    // Исход (барьерный метод, не зависит от произвольного TP):
    //   entry = close сигнальной свечи
    //   SL    = за хвостом пробоя + SLBuffer  ->  oneR = |entry - SL|
    //   Outcome = WIN  (цена дошла до +1R раньше -1R)
    //           = LOSS (-1R раньше +1R)
    //           = TIMEOUT (ни то ни другое за HorizonBars)
    //           = OPEN (не успело разрешиться до конца истории)
    //   Внутрибарно — пессимистично: при касании обоих барьеров в
    //   одной свече считаем, что первым сработал неблагоприятный.
    //   Дополнительно пишем MFE_R / MAE_R за горизонт.
    //
    // Детектируемые виды BOF (колонка PatternType):
    //   1 = пин/прокол одной свечой
    //   2 = двухсвечной Complex False Breakout (пред. свеча ЗАКРЫЛАСЬ
    //       за уровнем, текущая закрылась обратно внутри)
    //
    // ЗАПУСК: один раз на ПРОГРУЖЕННОЙ истории. Файл усекается на
    // OnRecalculate -> один детерминированный проход, без live-тиков.
    // ============================================================
    [DisplayName("Asia BOF Event Logger")]
    public class AsiaBofEventLogger : Indicator
    {
        #region INPUTS
        [Display(Name = "Asia Start Hour (UTC)", GroupName = "1. Asia Session")]
        public int AsiaStartHour { get; set; } = 0;
        [Display(Name = "Asia End Hour (UTC)", GroupName = "1. Asia Session")]
        public int AsiaEndHour { get; set; } = 7;

        // Окно сканирования широкое: час пишем как фичу, а не режем им выборку.
        [Display(Name = "Scan Start Hour (UTC)", GroupName = "2. Scan Window")]
        public int ScanStartHour { get; set; } = 7;
        [Display(Name = "Scan End Hour (UTC)", GroupName = "2. Scan Window")]
        public int ScanEndHour { get; set; } = 20;

        // Диапазон Asia НЕ фильтруем — пишем как фичу. Эти два значения
        // нужны только чтобы Python мог пометить RangeInBand для сравнения.
        [Display(Name = "Range Band Min (feature only)", GroupName = "3. Range (feature)")]
        public decimal RangeBandMin { get; set; } = 200m;
        [Display(Name = "Range Band Max (feature only)", GroupName = "3. Range (feature)")]
        public decimal RangeBandMax { get; set; } = 600m;

        [Display(Name = "SL Buffer (points)", GroupName = "4. Outcome")]
        public decimal SLBuffer { get; set; } = 20m;
        [Display(Name = "Horizon Bars", GroupName = "4. Outcome",
                 Description = "Сколько баров ждём разрешения барьера. 50 баров M15 = 12.5ч.")]
        public int HorizonBars { get; set; } = 50;

        [Display(Name = "EMA Period (feature)", GroupName = "5. EMA feature")]
        public int EmaPeriod { get; set; } = 50;

        [Display(Name = "Log File Path", GroupName = "6. Logging")]
        public string LogFilePath { get; set; } = "C:\\ATAS\\Logs\\AsiaBOF_Events.csv";
        #endregion

        #region NESTED
        private sealed class Candidate
        {
            public int Id;
            public int EntryBar;
            public DateTime EntryTime;
            public DateTime Day;
            public string Dir;          // LONG / SHORT
            public int PatternType;     // 1 = pin, 2 = two-candle
            // features
            public decimal AsiaHigh, AsiaLow, AsiaRange;
            public decimal BreakoutDepthPct;
            public decimal ClosePos;        // 0..1 внутри свечи
            public decimal WickBeyondLevel; // часть хвоста ЗА уровнем
            public decimal Body;
            public decimal WickVsBody;
            public decimal CandleRange;
            public decimal EmaDist;         // close - ema (со знаком)
            public bool AboveEma;
            public int Hour;
            public int BarsSinceAsiaEnd;
            // pricing
            public decimal Entry, SL, OneR;
            // outcome accumulators
            public decimal MfeR, MaeR;
            public bool Decided;
            public string Outcome;          // WIN / LOSS / TIMEOUT / OPEN
            public int BarsToResolve;
        }
        #endregion

        #region SERIES (hidden dummy to satisfy base)
        // Без VisualMode.Hidden (нет в этой сборке): пустая серия с ShowZeroValue=false ничего не рисует.
        private readonly ValueDataSeries _dummy = new ValueDataSeries("x") { ShowZeroValue = false };
        #endregion

        #region STATE
        [Browsable(false)] private DateTime _currentDay = DateTime.MinValue;
        [Browsable(false)] private decimal _asiaHigh = 0;
        [Browsable(false)] private decimal _asiaLow = decimal.MaxValue;
        [Browsable(false)] private bool _asiaComplete = false;
        [Browsable(false)] private int _asiaEndBar = 0;

        [Browsable(false)] private int _lastProcessedBar = -1;
        [Browsable(false)] private bool _logInitialized = false;
        [Browsable(false)] private int _counter = 0;
        [Browsable(false)] private readonly List<Candidate> _open = new List<Candidate>();

        // EMA (ручной расчёт, как в боевом индикаторе)
        [Browsable(false)] private decimal _emaPrev = 0;
        [Browsable(false)] private bool _emaInit = false;
        #endregion

        #region CTOR
        public AsiaBofEventLogger() : base(true)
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
            _lastProcessedBar = -1; _counter = 0;
            _open.Clear();
            _emaPrev = 0; _emaInit = false;

            // Усечение файла -> детерминированный одиночный проход.
            _logInitialized = false;
            TruncateLog();
        }
        #endregion

        #region EMA
        private decimal CalculateEMA(int bar)
        {
            if (bar < EmaPeriod) return GetCandle(bar).Close;
            decimal k = 2m / (EmaPeriod + 1m);
            if (!_emaInit)
            {
                decimal sum = 0;
                for (int i = bar - EmaPeriod + 1; i <= bar; i++) sum += GetCandle(i).Close;
                _emaPrev = sum / EmaPeriod;
                _emaInit = true;
                return _emaPrev;
            }
            _emaPrev = (GetCandle(bar).Close - _emaPrev) * k + _emaPrev;
            return _emaPrev;
        }
        #endregion

        #region MAIN
        protected override void OnCalculate(int bar, decimal value)
        {
            if (bar < EmaPeriod + 5) return;
            if (bar == CurrentBar - 1) return;          // пропускаем формирующийся бар
            if (bar <= _lastProcessedBar) return;       // строго по возрастанию
            _lastProcessedBar = bar;

            var c = GetCandle(bar);
            if (c == null || c.Time == DateTime.MinValue) return;

            decimal ema = CalculateEMA(bar);

            DateTime t = c.Time.ToUniversalTime();
            int hour = t.Hour;
            DateTime day = t.Date;

            if (day != _currentDay)
            {
                _currentDay = day;
                _asiaHigh = 0; _asiaLow = decimal.MaxValue;
                _asiaComplete = false;
            }

            // 1) сначала продвигаем исходы открытых кандидатов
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

            // 3) детекция кандидатов (ФИЛЬТРЫ ВЫКЛЮЧЕНЫ)
            if (!_asiaComplete) return;
            if (hour < ScanStartHour || hour >= ScanEndHour) return;
            if (_asiaLow == decimal.MaxValue || _asiaHigh == 0) return;

            decimal asiaRange = _asiaHigh - _asiaLow;
            if (asiaRange <= 0) return;

            decimal high = c.High, low = c.Low, close = c.Close, open = c.Open;
            decimal candleRange = high - low;
            if (candleRange <= 0) return;

            bool brokeHigh = high > _asiaHigh;
            bool brokeLow = low < _asiaLow;
            bool closeInHigh = close < _asiaHigh;
            bool closeInLow = close > _asiaLow;

            decimal prevClose = GetCandle(bar - 1).Close;

            // SHORT pin (вид 1)
            if (brokeHigh && closeInHigh)
                AddCandidate("SHORT", 1, bar, t, day, asiaRange, c, ema, hour);
            // LONG pin (вид 1)
            if (brokeLow && closeInLow)
                AddCandidate("LONG", 1, bar, t, day, asiaRange, c, ema, hour);
            // SHORT two-candle (вид 2): пред. свеча закрылась ВЫШЕ уровня, эта — обратно
            if (prevClose > _asiaHigh && closeInHigh)
                AddCandidate("SHORT", 2, bar, t, day, asiaRange, c, ema, hour);
            // LONG two-candle (вид 2)
            if (prevClose < _asiaLow && closeInLow)
                AddCandidate("LONG", 2, bar, t, day, asiaRange, c, ema, hour);
        }
        #endregion

        #region CANDIDATE BUILD
        private void AddCandidate(string dir, int patternType, int bar, DateTime t, DateTime day,
                                  decimal asiaRange, IndicatorCandle c, decimal ema, int hour)
        {
            decimal high = c.High, low = c.Low, close = c.Close, open = c.Open;
            decimal candleRange = high - low;

            decimal entry = close;
            decimal sl, depthPct, wickBeyond;
            if (dir == "SHORT")
            {
                sl = high + SLBuffer;
                depthPct = (high - _asiaHigh) / asiaRange;
                wickBeyond = high - _asiaHigh;
            }
            else
            {
                sl = low - SLBuffer;
                depthPct = (_asiaLow - low) / asiaRange;
                wickBeyond = _asiaLow - low;
            }

            decimal oneR = Math.Abs(entry - sl);
            if (oneR <= 0) return;

            decimal body = Math.Abs(close - open);
            decimal tick = InstrumentInfo?.TickSize ?? 1m;
            decimal wickVsBody = wickBeyond / Math.Max(body, tick);
            decimal closePos = (close - low) / candleRange; // 0..1

            _counter++;
            _open.Add(new Candidate
            {
                Id = _counter,
                EntryBar = bar,
                EntryTime = t,
                Day = day,
                Dir = dir,
                PatternType = patternType,
                AsiaHigh = _asiaHigh,
                AsiaLow = _asiaLow,
                AsiaRange = asiaRange,
                BreakoutDepthPct = depthPct,
                ClosePos = closePos,
                WickBeyondLevel = wickBeyond,
                Body = body,
                WickVsBody = wickVsBody,
                CandleRange = candleRange,
                EmaDist = close - ema,
                AboveEma = close > ema,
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
                if (bar <= k.EntryBar) continue; // исход считаем со СЛЕДУЮЩЕГО бара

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

                // пессимистично: если в одной свече задеты оба барьера — первым неблагоприятный
                if (advR >= 1m)
                {
                    k.Outcome = "LOSS"; k.Decided = true;
                }
                else if (favR >= 1m)
                {
                    k.Outcome = "WIN"; k.Decided = true;
                }
                else if (bar - k.EntryBar >= HorizonBars)
                {
                    k.Outcome = "TIMEOUT"; k.Decided = true;
                }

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
                    "Id,EntryTime,Day,Dir,PatternType,AsiaHigh,AsiaLow,AsiaRange,RangeInBand," +
                    "BreakoutDepthPct,ClosePos,WickBeyondLevel,Body,WickVsBody,CandleRange," +
                    "EmaDist,AboveEma,Hour,BarsSinceAsiaEnd,Entry,SL,OneR," +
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
                int win = k.Outcome == "WIN" ? 1 : (k.Outcome == "LOSS" ? 0 : -1); // -1 = не бинарно
                string line = string.Format(inv,
                    "{0},{1:yyyy-MM-dd HH:mm},{2:yyyy-MM-dd},{3},{4},{5:F2},{6:F2},{7:F2},{8}," +
                    "{9:F4},{10:F4},{11:F2},{12:F2},{13:F3},{14:F2}," +
                    "{15:F2},{16},{17},{18},{19:F2},{20:F2},{21:F2}," +
                    "{22},{23},{24:F3},{25:F3},{26}\n",
                    k.Id, k.EntryTime, k.Day, k.Dir, k.PatternType,
                    k.AsiaHigh, k.AsiaLow, k.AsiaRange, rangeInBand,
                    k.BreakoutDepthPct, k.ClosePos, k.WickBeyondLevel, k.Body, k.WickVsBody, k.CandleRange,
                    k.EmaDist, k.AboveEma ? 1 : 0, k.Hour, k.BarsSinceAsiaEnd, k.Entry, k.SL, k.OneR,
                    k.Outcome, win, k.MfeR, k.MaeR, k.BarsToResolve);
                File.AppendAllText(LogFilePath, line, System.Text.Encoding.UTF8);
            }
            catch { }
        }
        #endregion
    }
}
