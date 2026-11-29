using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AROthello.Experiment
{
    /// <summary>試行 1 回分の書き出し内容。</summary>
    public class TrialLog
    {
        public TrialMetadata Metadata;
        public TrialResult Trial;
        /// <summary>手順ごとの平均 FPS (Trial.Steps と同じ順)</summary>
        public List<double> StepFps = new List<double>();
        /// <summary>試行全体の平均 FPS</summary>
        public double AverageFps;
        public DateTime StartedAt;
        public DateTime CompletedAt;
        /// <summary>拡張子なしのファイル名</summary>
        public string FileBaseName;
        /// <summary>ステップ CSV 全体 (ヘッダー込み)</summary>
        public string StepCsv;
        /// <summary>サマリー CSV の 1 行 (ヘッダーなし)</summary>
        public string SummaryRow;

        public string SummaryText =>
            $"[Experiment] {Trial?.Pattern?.patternId} subject={Metadata?.subjectId} condition={Metadata?.condition} order={Metadata?.order} " +
            $"TCT={ExperimentCsv.FormatNumber(Trial?.TotalTimeSec ?? 0)}s errors={Trial?.TotalErrorCount ?? 0} avgFPS={ExperimentCsv.FormatNumber(AverageFps)}";
    }

    /// <summary>TrialLog の書き出し先。</summary>
    public interface ITrialLogSink
    {
        /// <summary>書き出して、ステップ CSV のパス (またはそれに相当する識別子) を返す。失敗時は例外。</summary>
        string Write(TrialLog log);
    }

    /// <summary>
    /// ディレクトリへ書き出す。ステップ CSV は 1 試行 1 ファイル、サマリーは trial_summary.csv に 1 行ずつ追記する。
    /// Excel で文字化けしないよう UTF-8 (BOM 付き) で書く。
    /// </summary>
    public class FileTrialLogSink : ITrialLogSink
    {
        public const string SummaryFileName = "trial_summary.csv";
        private static readonly Encoding Utf8Bom = new UTF8Encoding(true);

        public string Directory { get; }

        public FileTrialLogSink(string directory)
        {
            Directory = directory ?? throw new ArgumentNullException(nameof(directory));
        }

        public string Write(TrialLog log)
        {
            System.IO.Directory.CreateDirectory(Directory);

            string path = Path.Combine(Directory, log.FileBaseName + ".csv");
            for (int n = 2; File.Exists(path); n++)
            {
                path = Path.Combine(Directory, $"{log.FileBaseName}_{n}.csv");
            }
            File.WriteAllText(path, log.StepCsv, Utf8Bom);

            string summaryPath = Path.Combine(Directory, SummaryFileName);
            RotateIfHeaderChanged(summaryPath, ExperimentCsv.SummaryHeader);
            if (!File.Exists(summaryPath))
            {
                File.WriteAllText(summaryPath, ExperimentCsv.SummaryHeader + "\n", Utf8Bom);
            }
            File.AppendAllText(summaryPath, log.SummaryRow + "\n", Utf8Bom);
            return path;
        }

        /// <summary>
        /// 既存ファイルの見出し行が今の書式と違えば (列を足す前の古いファイル)、名前を変えて残し、新しいファイルを始める。
        /// 古いファイルは消さない (試行回数を数えるときは両方読む)。
        /// </summary>
        public static void RotateIfHeaderChanged(string path, string header)
        {
            if (!File.Exists(path)) return;
            string first;
            using (var reader = new StreamReader(path, Encoding.UTF8, true)) first = reader.ReadLine() ?? "";
            if (first.TrimStart('﻿') == header) return;
            string dir = Path.GetDirectoryName(path) ?? "";
            string name = Path.GetFileNameWithoutExtension(path);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string moved = Path.Combine(dir, $"{name}_before_{stamp}.csv");
            for (int n = 2; File.Exists(moved); n++) moved = Path.Combine(dir, $"{name}_before_{stamp}_{n}.csv");
            File.Move(path, moved);
        }
    }

    /// <summary>
    /// ExperimentStateMachine のイベントを購読し、試行完了時にログを書き出す (Unity に依存しない)。
    /// FPS は AddFrame でフレーム時間を受け取り、手順ごとと試行全体の平均を求める。
    /// </summary>
    public class ExperimentLogRecorder : IDisposable
    {
        private readonly ExperimentStateMachine _sm;
        private readonly ITrialLogSink _sink;
        private readonly Func<DateTime> _clock;
        private readonly FrameRateAccumulator _trialFps = new FrameRateAccumulator();
        private readonly FrameRateAccumulator _stepFps = new FrameRateAccumulator();
        private readonly List<double> _stepFpsList = new List<double>();

        private TrialMetadata _trialMetadata;
        private DateTime _startedAt;

        /// <summary>次に始まる試行に使う被験者情報 (試行開始時にコピーされる)。</summary>
        public TrialMetadata Metadata { get; set; } = new TrialMetadata();

        public string LastWrittenPath { get; private set; }
        public string LastError { get; private set; }
        public TrialLog LastLog { get; private set; }

        /// <summary>
        /// true なら、手動計測の試行 (紙) は完了時に書かず、CommitPendingTrial (評価で間違い数を入れたとき) まで待つ。
        /// 評価をとばして次の試行を始めた・やめたときは、間違い数なしのまま書く (記録は失わない)。
        /// </summary>
        public bool DeferManualTrials { get; set; }

        /// <summary>書くのを待っている手動計測の試行 (無ければ null)。</summary>
        public TrialLog PendingLog { get; private set; }
        public bool HasPendingTrial => PendingLog != null;

        /// <summary>書き出しに成功した (ログ, パス)。</summary>
        public event Action<TrialLog, string> TrialLogged;
        /// <summary>書き出しに失敗した (ログ, エラーメッセージ)。</summary>
        public event Action<TrialLog, string> TrialLogFailed;

        public ExperimentLogRecorder(ExperimentStateMachine stateMachine, ITrialLogSink sink, Func<DateTime> clock = null)
        {
            _sm = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
            _sink = sink;
            _clock = clock ?? (() => DateTime.Now);

            _sm.TrialStarted += OnTrialStarted;
            _sm.StepStarted += OnStepStarted;
            _sm.StepCompleted += OnStepCompleted;
            _sm.StepReverted += OnStepReverted;
            _sm.TrialCompleted += OnTrialCompleted;
        }

        public void Dispose()
        {
            FlushPendingTrial();
            _sm.TrialStarted -= OnTrialStarted;
            _sm.StepStarted -= OnStepStarted;
            _sm.StepCompleted -= OnStepCompleted;
            _sm.StepReverted -= OnStepReverted;
            _sm.TrialCompleted -= OnTrialCompleted;
        }

        /// <summary>1 フレーム分の時間 (秒) を加える。試行中のみ集計する。</summary>
        public void AddFrame(double deltaSeconds)
        {
            if (_sm.State != ExperimentState.Running) return;
            _trialFps.AddFrame(deltaSeconds);
            _stepFps.AddFrame(deltaSeconds);
        }

        /// <summary>
        /// 待っている手動計測の試行を、その TrialResult の今の内容 (評価で入れた間違い数など) で書き出す。
        /// 待っている試行が無ければ false。書き出しに失敗したときも false (LastError に理由)。
        /// </summary>
        public bool CommitPendingTrial()
        {
            TrialLog log = PendingLog;
            if (log == null) return false;
            PendingLog = null;
            log.StepCsv = ExperimentCsv.BuildStepCsv(log.Metadata, log.Trial, log.StepFps);
            log.SummaryRow = ExperimentCsv.FormatSummaryRow(log.Metadata, log.Trial, log.AverageFps, log.StartedAt, log.CompletedAt);
            return WriteLog(log);
        }

        /// <summary>評価を待たずに次へ進んだ (またはやめた) とき、待っている試行を間違い数なしのまま書く。</summary>
        private void FlushPendingTrial()
        {
            if (PendingLog != null) CommitPendingTrial();
        }

        private void OnTrialStarted(InstructionPatternData pattern, double time)
        {
            FlushPendingTrial();
            _trialMetadata = (Metadata ?? new TrialMetadata()).Clone();
            _startedAt = _clock();
            _trialFps.Reset();
            _stepFps.Reset();
            _stepFpsList.Clear();
        }

        private void OnStepStarted(int index, InstructionStep step)
        {
            _stepFps.Reset();
        }

        private void OnStepCompleted(StepResult result)
        {
            _stepFpsList.Add(_stepFps.AverageFps);
        }

        private void OnStepReverted(StepResult undone)
        {
            if (_stepFpsList.Count > 0) _stepFpsList.RemoveAt(_stepFpsList.Count - 1);
        }

        private void OnTrialCompleted(TrialResult trial)
        {
            TrialMetadata meta = _trialMetadata ?? (Metadata ?? new TrialMetadata()).Clone();
            DateTime completedAt = _clock();
            double avgFps = _trialFps.AverageFps;

            var log = new TrialLog
            {
                Metadata = meta,
                Trial = trial,
                StepFps = new List<double>(_stepFpsList),
                AverageFps = avgFps,
                StartedAt = _startedAt,
                CompletedAt = completedAt,
                FileBaseName = string.Join("_",
                    ExperimentCsv.SanitizeFileName(meta.subjectId, "subject"),
                    ExperimentCsv.SanitizeFileName(meta.condition, "cond"),
                    "o" + meta.order,
                    ExperimentCsv.SanitizeFileName(trial?.Pattern?.patternId, "pattern"),
                    completedAt.ToString("yyyyMMdd_HHmmss")),
                StepCsv = ExperimentCsv.BuildStepCsv(meta, trial, _stepFpsList),
                SummaryRow = ExperimentCsv.FormatSummaryRow(meta, trial, avgFps, _startedAt, completedAt)
            };
            LastLog = log;

            if (DeferManualTrials && trial != null && trial.IsManual)
            {
                FlushPendingTrial();
                PendingLog = log; // 評価で間違い数を入れてから書く
                return;
            }
            WriteLog(log);
        }

        private bool WriteLog(TrialLog log)
        {
            if (_sink == null) return false;
            try
            {
                LastWrittenPath = _sink.Write(log);
                LastError = null;
                TrialLogged?.Invoke(log, LastWrittenPath);
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                TrialLogFailed?.Invoke(log, ex.Message);
                return false;
            }
        }
    }
}
