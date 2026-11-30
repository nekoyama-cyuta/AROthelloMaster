using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace AROthello.Experiment.Tests
{
    /// <summary>実験ID (被験者・試行番号)・評価・直後アンケートの流れと、その記録。</summary>
    public class ExperimentSessionTests
    {
        private const double Dt = 0.1;

        private ExperimentStateMachine _sm;
        private BoardState _board;
        private string _dir;
        private readonly List<Object> _created = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            // 以下のテストの時刻は、正解も誤りも 0.4 秒で確定する前提で組んでいる
            _sm = new ExperimentStateMachine { RequireSetupBeforeRunning = true, CorrectDebounceSec = ExperimentStateMachine.DefaultDebounceSec };
            _board = new BoardState();
            _dir = Path.Combine(Path.GetTempPath(), "aro_session_" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object o in _created) if (o != null) Object.DestroyImmediate(o);
            _created.Clear();
            if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
        }

        private T Track<T>(T obj) where T : Object { _created.Add(obj); return obj; }

        private static InstructionPatternData Pattern(string id = "SES")
        {
            return new InstructionPatternData
            {
                patternId = id,
                difficulty = 1,
                stepCount = 4,
                initialStones = new InstructionStone[0],
                steps = new[]
                {
                    new InstructionStep { step = 1, col = 3, row = 2, coord = "D3", color = "B" },
                    new InstructionStep { step = 2, col = 2, row = 3, coord = "C4", color = "W" },
                    new InstructionStep { step = 3, col = 5, row = 4, coord = "F5", color = "B" },
                    new InstructionStep { step = 4, col = 6, row = 5, coord = "G6", color = "W" }
                }
            };
        }

        private void Feed(double from, double to)
        {
            int n = (int)Math.Round((to - from) / Dt);
            for (int i = 0; i <= n; i++) _sm.ProcessBoard(_board, from + i * Dt);
        }

        private string ReadFile(string name) => File.ReadAllText(Path.Combine(_dir, name), Encoding.UTF8).TrimStart('﻿');

        /// <summary>CSV の最後の行の、見出しが column の値 (値にカンマを含まない列だけに使う)。</summary>
        private string CsvValue(string name, string column)
        {
            string[] lines = ReadFile(name).Split(new[] { '\n' }, System.StringSplitOptions.RemoveEmptyEntries);
            int i = System.Array.IndexOf(lines[0].Trim().Split(','), column);
            Assert.GreaterOrEqual(i, 0, column);
            return lines[lines.Length - 1].Trim().Split(',')[i];
        }

        // ---------------- 状態管理: 実験ID (Setup) ----------------

        [Test]
        public void Setup_IsInsertedBetweenInitialCheckAndRunning()
        {
            Assert.IsTrue(_sm.LoadPattern(Pattern()));
            _sm.BeginCalibration();
            _sm.CompleteCalibration(0);
            Feed(0.0, 0.5);
            Assert.AreEqual(ExperimentState.Setup, _sm.State, "board ready -> setup, not running");
            Assert.IsTrue(_sm.ForceAdvance(0.6));
            Assert.AreEqual(ExperimentState.Running, _sm.State, "force advance in setup starts the trial");
        }

        [Test]
        public void Setup_StartTrial_AndBoardDisturbanceReturnsToCheck()
        {
            _sm.LoadPattern(Pattern());
            _sm.BeginCalibration();
            _sm.CompleteCalibration(0);
            Feed(0.0, 0.5);
            Assert.AreEqual(ExperimentState.Setup, _sm.State);

            _board.Set(0, 0, StoneColor.Black);
            Feed(0.6, 0.8);
            Assert.AreEqual(ExperimentState.Setup, _sm.State, "short glitches are ignored");
            Feed(0.9, 1.4);
            Assert.AreEqual(ExperimentState.InitialBoardCheck, _sm.State, "board disturbed -> check again");
            Assert.AreEqual(1, _sm.LastInitialMismatches.Count);

            _board.Clear();
            Feed(1.5, 2.0);
            Assert.AreEqual(ExperimentState.Setup, _sm.State);
            Assert.IsTrue(_sm.StartTrial(2.1));
            Assert.AreEqual(ExperimentState.Running, _sm.State);
            Assert.AreEqual(2.1, _sm.TrialStartTime, 1e-9);
            Assert.IsFalse(_sm.StartTrial(2.2), "only from setup");
        }

        [Test]
        public void Setup_AfterSkippedCheck_DoesNotWatchTheBoard()
        {
            _sm.LoadPattern(Pattern());
            _sm.BeginCalibration();
            _sm.CompleteCalibration(0);
            _board.Set(0, 0, StoneColor.White);
            Assert.IsTrue(_sm.ForceAdvance(0.1));
            Assert.AreEqual(ExperimentState.Setup, _sm.State);
            Feed(0.2, 1.0);
            Assert.AreEqual(ExperimentState.Setup, _sm.State, "the experimenter skipped the check on purpose");
        }

        [Test]
        public void WithoutSetup_BehavesAsBefore()
        {
            _sm.RequireSetupBeforeRunning = false;
            _sm.LoadPattern(Pattern());
            _sm.BeginCalibration();
            _sm.CompleteCalibration(0);
            Feed(0.0, 0.5);
            Assert.AreEqual(ExperimentState.Running, _sm.State);
        }

        // ---------------- CSV の読み取り ----------------

        [Test]
        public void Csv_Parse_HandlesQuotesNewlinesAndBom()
        {
            string text = "﻿a,b,c\n1,\"x,y\",\"he said \"\"hi\"\"\"\n2,\"line1\nline2\",\n\n";
            List<string[]> rows = ExperimentCsv.Parse(text);
            Assert.AreEqual(3, rows.Count);
            CollectionAssert.AreEqual(new[] { "a", "b", "c" }, rows[0]);
            CollectionAssert.AreEqual(new[] { "1", "x,y", "he said \"hi\"" }, rows[1]);
            CollectionAssert.AreEqual(new[] { "2", "line1\nline2", "" }, rows[2]);

            string escaped = string.Join(",", ExperimentCsv.Escape("S,1"), ExperimentCsv.Escape("say \"x\""));
            CollectionAssert.AreEqual(new[] { "S,1", "say \"x\"" }, ExperimentCsv.Parse(escaped)[0], "round trip");
        }

        // ---------------- 被験者の一覧 ----------------

        [Test]
        public void Subjects_AddRenameEditDelete_ArePersisted()
        {
            var reg = new SubjectRegistry(Path.Combine(_dir, SubjectRegistry.FileName), () => new DateTime(2026, 11, 28, 10, 0, 0));
            SubjectInfo a = reg.Add("山田");
            SubjectInfo b = reg.Add("佐藤, 花子");
            Assert.IsNull(reg.Add("  "), "empty name is rejected");
            Assert.AreEqual("S01", a.Id);
            Assert.AreEqual("S02", b.Id);

            Assert.IsTrue(reg.Rename("S01", "山田 太郎"));
            var info = reg.Find("S02").Clone();
            info.Age = "23";
            info.DominantEye = "右";
            Assert.IsTrue(reg.Update(info));
            Assert.IsTrue(reg.Delete("S01"));
            Assert.IsFalse(reg.Delete("S01"), "already deleted");

            var reloaded = new SubjectRegistry(reg.Path);
            Assert.AreEqual(2, reloaded.All.Count, "deleted subjects stay in the file");
            Assert.AreEqual(1, reloaded.Active.Count);
            Assert.AreEqual("佐藤, 花子", reloaded.Active[0].Name, "commas survive the round trip");
            Assert.AreEqual("23", reloaded.Active[0].Age);
            Assert.AreEqual("右", reloaded.Active[0].DominantEye);
            Assert.IsTrue(reloaded.Find("S01").Deleted);
            Assert.AreEqual("山田 太郎", reloaded.Find("S01").Name);
            Assert.AreEqual("S03", reloaded.NextId(), "numbers are not reused after deletion");
            StringAssert.StartsWith(SubjectRegistry.Header, ReadFile(SubjectRegistry.FileName));
        }

        // ---------------- 記録 (試行回数・評価・アンケート) ----------------

        private static TrialResult Trial(InstructionPatternData p, double tct, int errors)
        {
            return new TrialResult
            {
                Pattern = p,
                TotalTimeSec = tct,
                TotalErrorCount = errors,
                Steps = p.steps.Select((s, i) => new StepResult { StepIndex = i, Step = s, IsOverride = i == 0 }).ToList()
            };
        }

        private void WriteSummary(TrialMetadata meta, TrialResult trial, DateTime completed)
        {
            var sink = new FileTrialLogSink(_dir);
            sink.Write(new TrialLog
            {
                Metadata = meta,
                Trial = trial,
                FileBaseName = "t_" + Guid.NewGuid().ToString("N"),
                StepCsv = ExperimentCsv.BuildStepCsv(meta, trial, null),
                SummaryRow = ExperimentCsv.FormatSummaryRow(meta, trial, 60, completed, completed)
            });
        }

        [Test]
        public void Store_CountsTrialsFromSummary_IncludingOldFormatFiles()
        {
            Directory.CreateDirectory(_dir);
            // 列を足す前の古い書式のファイル (experiment_id 列が無い)
            File.WriteAllText(Path.Combine(_dir, FileTrialLogSink.SummaryFileName),
                "subject_id,condition,order,pattern_id,difficulty,step_count,tct_sec,total_errors,override_count,avg_fps,started_at,completed_at,note\n" +
                "S01,AR,1,OLD,1,3,10.00,0,0,60.00,2026-11-01T10:00:00,2026-11-01T10:00:10,\n", Encoding.UTF8);

            var store = new ExperimentRecordStore(_dir);
            Assert.AreEqual(1, store.CountTrials("S01"));

            var meta = new TrialMetadata { subjectId = "S01", condition = "AR", order = 2, experimentId = "S01-AR-T02" };
            WriteSummary(meta, Trial(Pattern("NEW"), 20.6, 1), new DateTime(2026, 11, 28, 10, 0, 0));
            Assert.IsTrue(Directory.GetFiles(_dir, "trial_summary_before_*.csv").Length == 1, "the old file is kept under a new name");
            StringAssert.StartsWith(ExperimentCsv.SummaryHeader, ReadFile(FileTrialLogSink.SummaryFileName));

            Assert.AreEqual(2, store.CountTrials("S01"));
            Assert.AreEqual(0, store.CountTrials("S02"));

            Assert.IsTrue(store.WriteEvaluation(meta, Trial(Pattern("NEW"), 20.6, 1),
                new TrialEvaluation { Success = false, FailReason = "置き間違い", Memo = "照明, 暗め", EvaluatedAt = new DateTime(2026, 11, 28, 10, 1, 0) },
                new DateTime(2026, 11, 28, 10, 0, 0)));
            List<TrialHistoryEntry> history = store.ListTrials("S01");
            Assert.AreEqual(2, history.Count);
            Assert.AreEqual("OLD", history[0].PatternId);
            Assert.AreEqual("", history[0].Result, "old trials are unrated");
            Assert.AreEqual("NEW", history[1].PatternId);
            Assert.AreEqual(2, history[1].TrialNo);
            Assert.AreEqual("fail", history[1].Result);

            List<string[]> eval = ExperimentCsv.Parse(ReadFile(ExperimentRecordStore.EvaluationFileName));
            Dictionary<string, int> col = ExperimentCsv.IndexHeader(eval[0]);
            Assert.AreEqual(ExperimentRecordStore.EvaluationHeader, string.Join(",", eval[0]));
            Assert.AreEqual("S01-AR-T02", ExperimentCsv.Field(eval[1], col, "experiment_id"));
            Assert.AreEqual("fail", ExperimentCsv.Field(eval[1], col, "result"));
            Assert.AreEqual("置き間違い", ExperimentCsv.Field(eval[1], col, "fail_reason"));
            Assert.AreEqual("照明, 暗め", ExperimentCsv.Field(eval[1], col, "memo"));
            Assert.AreEqual("1", ExperimentCsv.Field(eval[1], col, "override_count"));
            Assert.AreEqual("20.60", ExperimentCsv.Field(eval[1], col, "tct_sec"));
        }

        [Test]
        public void Questionnaire_DefaultAndJsonDefinition()
        {
            QuestionnaireDefinition d = QuestionnaireDefinition.Default;
            Assert.AreEqual(1, d.Count);
            Assert.AreEqual(9, d.questions[0].Max);
            Assert.AreEqual("どちらでもない（普通）", d.questions[0].LabelOf(5));
            Assert.AreEqual("", d.questions[0].LabelOf(10));

            TextAsset asset = Resources.Load<TextAsset>("ExperimentQuestionnaire");
            Assert.IsNotNull(asset, "the questionnaire JSON ships in Resources");
            QuestionnaireDefinition fromJson = QuestionnaireDefinition.FromJson(asset.text, JsonUtility.FromJson<QuestionnaireDefinition>);
            Assert.IsNotNull(fromJson);
            Assert.AreEqual("Q1", fromJson.questions[0].id);
            CollectionAssert.AreEqual(d.questions[0].labels, fromJson.questions[0].labels);
            StringAssert.Contains("**次に石を置く場所を探して配置するために費やした精神的な労力**", fromJson.questions[0].text);

            Assert.IsNull(QuestionnaireDefinition.FromJson("{\"questions\":[]}", JsonUtility.FromJson<QuestionnaireDefinition>));
            Assert.IsNull(QuestionnaireDefinition.FromJson("not json", JsonUtility.FromJson<QuestionnaireDefinition>));
        }

        // ---------------- 実験者操作: 1 試行の流れ ----------------

        private (ExperimentOperator op, ExperimentLogRecorder rec, double[] now) CreateSession()
        {
            var lib = new InstructionLibrary();
            lib.Add(new InstructionParseResult { SourceName = "test", Patterns = { Pattern("P1"), Pattern("P2") } });
            double[] now = { 0 };
            var meta = new TrialMetadata { condition = "AR" };
            var op = new ExperimentOperator(_sm, lib, meta, () => now[0])
            {
                Store = new ExperimentRecordStore(_dir),
                WallClock = () => new DateTime(2026, 11, 28, 10, 0, 0)
            };
            var rec = new ExperimentLogRecorder(_sm, new FileTrialLogSink(_dir), () => new DateTime(2026, 11, 28, 10, 0, 0)) { Metadata = meta };
            op.Recorder = rec;
            return (op, rec, now);
        }

        private void RunToSetup(ExperimentOperator op, double[] now)
        {
            if (_sm.State == ExperimentState.Idle)
            {
                Assert.IsTrue(op.PrimaryAction());   // 位置合わせを始める
                Assert.IsTrue(op.PrimaryAction());   // 位置OK・初期配置へ
            }
            Assert.AreEqual(ExperimentState.InitialBoardCheck, _sm.State);
            Feed(now[0], now[0] + 0.5);
            now[0] += 0.6;
            Assert.AreEqual(OperatorStep.Setup, op.Step);
        }

        private void FinishTrial(ExperimentOperator op, double[] now)
        {
            for (int i = 0; i < _sm.StepTotal; i++) { now[0] += 1.0; Assert.IsTrue(op.ForceAdvance()); }
            Assert.AreEqual(OperatorStep.Completed, op.Step);
        }

        [Test]
        public void Operator_FullTrial_SetupEvaluationSurvey_AndNextTrialNumber()
        {
            var (op, rec, now) = CreateSession();
            op.LoadSelectedPattern();
            RunToSetup(op, now);

            Assert.IsFalse(op.CanPrimaryAction, "needs a subject first");
            Assert.IsFalse(op.StartTrial());
            SubjectInfo s = op.AddSubject("山田");
            Assert.AreEqual("S01", s.Id);
            Assert.AreEqual("S01", op.Metadata.subjectId);
            Assert.AreEqual("山田", op.Metadata.subjectName);
            Assert.AreEqual(1, op.Metadata.order);
            Assert.AreEqual("S01-AR-T01", op.Metadata.experimentId);
            Assert.AreEqual("試行を始める", op.PrimaryActionLabel);

            op.AdjustTrialNo(+1);
            Assert.AreEqual("S01-AR-T02", op.Metadata.experimentId);
            op.AdjustTrialNo(-5);
            Assert.AreEqual(1, op.Metadata.order, "never below 1");

            Assert.IsTrue(op.PrimaryAction());
            Assert.AreEqual(OperatorStep.Running, op.Step);
            FinishTrial(op, now);
            Assert.AreEqual("S01-AR-T01", rec.LastLog.Metadata.experimentId, "the trial log carries the experiment ID");
            StringAssert.Contains("S01-AR-T01", rec.LastLog.SummaryRow);

            // 完了 → 評価
            Assert.AreEqual("評価へ", op.PrimaryActionLabel);
            Assert.IsTrue(op.PrimaryAction());
            Assert.AreEqual(OperatorStep.Evaluation, op.Step);
            Assert.IsFalse(op.CanPrimaryAction, "success / fail must be chosen");
            Assert.IsFalse(op.RecordEvaluation());
            op.SetFailReason("認識の不具合");
            Assert.AreEqual(false, op.Evaluation.Success, "choosing a reason means failure");
            op.SetMemo("途中で照明が変わった");
            Assert.IsTrue(op.CanPrimaryAction);
            Assert.AreEqual("記録してアンケートへ", op.PrimaryActionLabel);
            Assert.IsTrue(op.PrimaryAction());

            // アンケート
            Assert.AreEqual(OperatorStep.Survey, op.Step);
            Assert.AreEqual("Q1", op.CurrentQuestion.id);
            Assert.IsFalse(op.CanPrimaryAction, "no default answer");
            op.SetAnswer(0);
            Assert.IsNull(op.CurrentAnswer, "out of range");
            now[0] += 4.25;
            op.SetAnswer(6);
            Assert.AreEqual("回答を記録して次の試行へ", op.PrimaryActionLabel);
            Assert.IsTrue(op.PrimaryAction());

            // 次の試行: 位置合わせを飛ばして初期配置から、試行番号は記録から 2
            Assert.AreEqual(OperatorStep.InitialBoardCheck, op.Step);
            RunToSetup(op, now);
            Assert.AreEqual(2, op.Metadata.order, "counted from trial_summary.csv");
            Assert.AreEqual("S01-AR-T02", op.Metadata.experimentId);

            List<string[]> eval = ExperimentCsv.Parse(ReadFile(ExperimentRecordStore.EvaluationFileName));
            Dictionary<string, int> ec = ExperimentCsv.IndexHeader(eval[0]);
            Assert.AreEqual(2, eval.Count);
            Assert.AreEqual("S01-AR-T01", ExperimentCsv.Field(eval[1], ec, "experiment_id"));
            Assert.AreEqual("山田", ExperimentCsv.Field(eval[1], ec, "subject_name"));
            Assert.AreEqual("fail", ExperimentCsv.Field(eval[1], ec, "result"));
            Assert.AreEqual("認識の不具合", ExperimentCsv.Field(eval[1], ec, "fail_reason"));
            Assert.AreEqual("途中で照明が変わった", ExperimentCsv.Field(eval[1], ec, "memo"));

            List<string[]> q = ExperimentCsv.Parse(ReadFile(ExperimentRecordStore.QuestionnaireFileName));
            Dictionary<string, int> qc = ExperimentCsv.IndexHeader(q[0]);
            Assert.AreEqual(ExperimentRecordStore.QuestionnaireHeader, string.Join(",", q[0]));
            Assert.AreEqual("S01-AR-T01", ExperimentCsv.Field(q[1], qc, "experiment_id"));
            Assert.AreEqual("Q1", ExperimentCsv.Field(q[1], qc, "question_id"));
            Assert.AreEqual("6", ExperimentCsv.Field(q[1], qc, "answer"));
            Assert.AreEqual("やや高い", ExperimentCsv.Field(q[1], qc, "answer_label"));
            Assert.AreEqual("4.25", ExperimentCsv.Field(q[1], qc, "answer_time_sec"));
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Operator_SuccessWithoutQuestions_GoesStraightToNextTrial()
        {
            var (op, rec, now) = CreateSession();
            op.Questionnaire = new QuestionnaireDefinition();
            op.LoadSelectedPattern();
            RunToSetup(op, now);
            op.AddSubject("佐藤");
            op.StartTrial();
            FinishTrial(op, now);
            op.BeginEvaluation();
            op.SetFailReason("その他");
            op.SetResult(true);
            Assert.AreEqual("", op.Evaluation.FailReason, "success clears the failure reason");
            Assert.IsTrue(op.RecordEvaluation());
            Assert.AreEqual(OperatorStep.InitialBoardCheck, op.Step);
            Assert.IsFalse(File.Exists(Path.Combine(_dir, ExperimentRecordStore.QuestionnaireFileName)));
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Operator_PatternChangeDuringSetup_RechecksInitialBoard_AndResetAbortsEvaluation()
        {
            var (op, rec, now) = CreateSession();
            op.LoadSelectedPattern();
            RunToSetup(op, now);
            Assert.IsTrue(op.SelectNextPattern(), "pattern can still change before the trial");
            Assert.AreEqual("P2", _sm.Pattern.patternId);
            Assert.AreEqual(OperatorStep.InitialBoardCheck, op.Step, "new pattern -> check its initial board again");

            RunToSetup(op, now);
            op.AddSubject("山田");
            op.StartTrial();
            Assert.IsFalse(op.SelectNextPattern(), "locked while running");
            FinishTrial(op, now);
            op.BeginEvaluation();
            op.ResetTrial();
            Assert.AreEqual(OperatorStep.Idle, op.Step);
            Assert.IsFalse(File.Exists(Path.Combine(_dir, ExperimentRecordStore.EvaluationFileName)));
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Operator_DeleteSelectedSubject_ClearsSelection()
        {
            var (op, rec, now) = CreateSession();
            op.LoadSelectedPattern();
            RunToSetup(op, now);
            op.AddSubject("山田");
            Assert.IsTrue(op.RenameSubject("S01", "山田 太郎"));
            Assert.AreEqual("山田 太郎", op.Metadata.subjectName);
            Assert.IsTrue(op.DeleteSubject("S01"));
            Assert.AreEqual("", op.Metadata.subjectId);
            Assert.AreEqual("", op.Metadata.experimentId);
            Assert.IsFalse(op.SelectSubject("S01"), "deleted subjects cannot be selected");
            Assert.IsFalse(op.CanStartTrial);
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void ExperimentId_IsBuiltFromSubjectConditionAndTrial()
        {
            Assert.AreEqual("S01-AR-T03", ExperimentOperator.BuildExperimentId("S01", "AR", 3));
            Assert.AreEqual("S01-比較条件-T12", ExperimentOperator.BuildExperimentId("S01", "比較条件", 12));
            Assert.AreEqual("S01-NA-T01", ExperimentOperator.BuildExperimentId("S01", "", 1));
            Assert.AreEqual("S_1-A_B-T01", ExperimentOperator.BuildExperimentId("S-1", "A,B", 1), "no separators inside parts");
            Assert.AreEqual("", ExperimentOperator.BuildExperimentId("", "AR", 1));
        }

        // ---------------- 画面 ----------------

        [Test]
        public void Panel_SetupEvaluationSurvey_DrivenByButtons()
        {
            var (op, rec, now) = CreateSession();
            op.LoadSelectedPattern();
            var canvasGo = Track(new GameObject("Canvas", typeof(Canvas)));
            ExperimentOperatorPanel panel = Track(new GameObject("Panel")).AddComponent<ExperimentOperatorPanel>();
            panel.Initialize(op, canvasGo.GetComponent<Canvas>());
            panel.SetConditions("AR", "VR");

            panel.Buttons["primary"].onClick.Invoke();
            panel.Buttons["primary"].onClick.Invoke();
            Feed(0.0, 0.5);
            now[0] = 0.6;
            panel.RefreshAll();
            Assert.AreEqual(OperatorStep.Setup, panel.ShownStep);
            Assert.IsFalse(panel.Buttons["primary"].interactable, "no subject yet");

            // 被験者を追加 (ダイアログ)
            panel.Buttons["subject_add"].onClick.Invoke();
            Assert.IsTrue(panel.IsDialogOpen);
            panel.Inputs["dialog_name"].text = "山田";
            panel.Buttons["dialog_ok"].onClick.Invoke();
            Assert.IsFalse(panel.IsDialogOpen);
            Assert.AreEqual("S01", op.Metadata.subjectId);
            Assert.IsTrue(panel.Buttons.ContainsKey("subject_S01"), "the new subject is listed");
            Assert.IsTrue(panel.Buttons["primary"].interactable);

            panel.Buttons["cond_1"].onClick.Invoke();
            Assert.AreEqual("VR", op.Metadata.condition);
            Assert.AreEqual("S01-VR-T01", op.Metadata.experimentId);
            panel.Buttons["trial_plus"].onClick.Invoke();
            Assert.AreEqual(2, op.Metadata.order);
            panel.Buttons["trial_minus"].onClick.Invoke();
            Assert.AreEqual(1, op.Metadata.order);

            // ⋯ メニュー: 名前の変更
            panel.Buttons["subject_more_S01"].onClick.Invoke();
            Assert.IsTrue(panel.IsMenuOpen);
            panel.Buttons["menu_rename"].onClick.Invoke();
            Assert.IsFalse(panel.IsMenuOpen);
            Assert.IsTrue(panel.IsDialogOpen);
            Assert.AreEqual("山田", panel.Inputs["dialog_name"].text);
            panel.Inputs["dialog_name"].text = "山田 太郎";
            panel.Buttons["dialog_ok"].onClick.Invoke();
            Assert.AreEqual("山田 太郎", op.Store.Subjects.Find("S01").Name);

            // 試行
            Assert.AreEqual("試行を始める", panel.Labels["primary"].text);
            panel.Buttons["primary"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.Running, panel.ShownStep);
            for (int i = 0; i < 4; i++) { now[0] += 1; panel.Buttons["force"].onClick.Invoke(); }
            Assert.AreEqual(OperatorStep.Completed, panel.ShownStep);

            // 評価
            panel.Buttons["primary"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.Evaluation, panel.ShownStep);
            Assert.IsFalse(panel.Buttons["primary"].interactable);
            panel.Buttons["result_fail"].onClick.Invoke();
            panel.Buttons["reason_1"].onClick.Invoke();
            panel.Inputs["memo"].text = "メモ";
            Assert.AreEqual("メモ", op.Evaluation.Memo);
            Assert.AreEqual("認識の不具合", op.Evaluation.FailReason);
            Assert.IsTrue(panel.Buttons["primary"].interactable);
            panel.Buttons["primary"].onClick.Invoke();

            // アンケート
            Assert.AreEqual(OperatorStep.Survey, panel.ShownStep);
            Assert.IsTrue(panel.Buttons["q_8"].gameObject.activeSelf, "9 points");
            Assert.IsFalse(panel.Buttons["q_9"].gameObject.activeSelf);
            Assert.IsFalse(panel.Buttons["primary"].interactable);
            panel.Buttons["q_2"].onClick.Invoke();
            Assert.AreEqual(3, op.CurrentAnswer);
            panel.Buttons["primary"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.InitialBoardCheck, panel.ShownStep, "next trial starts at the initial board");

            StringAssert.Contains("S01-VR-T01", ReadFile(ExperimentRecordStore.EvaluationFileName));
            StringAssert.Contains(",3,低い,", ReadFile(ExperimentRecordStore.QuestionnaireFileName));

            // 次の試行の実験ID と、⋯ メニューからの削除 (2 回押し)
            Feed(now[0], now[0] + 0.5);
            panel.RefreshAll();
            Assert.AreEqual(OperatorStep.Setup, panel.ShownStep);
            Assert.AreEqual("S01-VR-T02", op.Metadata.experimentId);
            panel.Buttons["subject_more_S01"].onClick.Invoke();
            panel.Buttons["menu_delete"].onClick.Invoke();
            Assert.IsNotNull(op.SelectedSubject, "first press only arms the delete");
            StringAssert.StartsWith("もう一度押すと削除", panel.Labels["menu_delete"].text);
            panel.Buttons["menu_delete"].onClick.Invoke();
            Assert.IsTrue(op.Store.Subjects.Find("S01").Deleted);
            panel.RefreshAll();
            Assert.IsFalse(panel.Buttons.ContainsKey("subject_S01"));
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Panel_CornerDots_ShownDuringAlignment_HiddenWhenTrialStarts()
        {
            var (op, rec, now) = CreateSession();
            op.LoadSelectedPattern();
            Transform boardRoot = Track(new GameObject("Board")).transform;
            CalibrationDotsView dots = Track(new GameObject("Dots")).AddComponent<CalibrationDotsView>();
            dots.BoardRoot = boardRoot;
            var canvasGo = Track(new GameObject("Canvas", typeof(Canvas)));
            ExperimentOperatorPanel panel = Track(new GameObject("Panel")).AddComponent<ExperimentOperatorPanel>();
            panel.SetCalibrationDots(dots);
            panel.Initialize(op, canvasGo.GetComponent<Canvas>());
            Assert.IsFalse(dots.Visible);

            panel.Buttons["primary"].onClick.Invoke();
            Assert.IsTrue(dots.Visible, "shown when alignment starts");
            Assert.AreEqual("● 四隅の印を消す", panel.Labels["dots"].text);
            panel.Buttons["dots"].onClick.Invoke();
            Assert.IsFalse(dots.Visible, "the button still toggles them");
            panel.Buttons["dots"].onClick.Invoke();
            Assert.IsTrue(dots.Visible);

            panel.Buttons["primary"].onClick.Invoke();
            Feed(0.0, 0.5);
            Assert.AreEqual(OperatorStep.Setup, op.Step);
            Assert.IsTrue(dots.Visible, "kept through the initial board and experiment ID");

            op.AddSubject("山田");
            panel.Buttons["primary"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.Running, op.Step);
            Assert.IsFalse(dots.Visible, "hidden when the trial starts");

            op.ResetTrial();
            op.StartCalibration();
            Assert.IsTrue(dots.Visible);
            op.ResetTrial();
            Assert.IsFalse(dots.Visible, "hidden when back to idle");
            rec.Dispose();
            op.Dispose();
        }

        // ---------------- グラス画面の録画 ----------------

        private class FakeRecorder : IGlassesRecorder
        {
            public bool IsAvailable { get; set; } = true;
            public bool IsRecording { get; private set; }
            public bool FailStart;
            public RecordingSource? ForceActual;
            public readonly List<string> Started = new List<string>();
            public RecordingQuality LastQuality;
            public int StopCount;

            public void StartRecording(string path, RecordingSource source, RecordingQuality quality, Action<bool, RecordingSource, string> onStarted)
            {
                if (FailStart) { onStarted(false, source, "camera busy"); return; }
                Started.Add(path);
                LastQuality = quality;
                File.WriteAllText(path, "fake mp4");
                IsRecording = true;
                onStarted(true, ForceActual ?? source, null);
            }

            public void StopRecording(Action<bool, string> onStopped)
            {
                StopCount++;
                IsRecording = false;
                onStopped(true, null);
            }
        }

        private (ExperimentOperator op, ExperimentLogRecorder rec, double[] now, FakeRecorder cam, ExperimentRecordingController rc) CreateRecordingSession()
        {
            var (op, rec, now) = CreateSession();
            var cam = new FakeRecorder();
            var rc = new ExperimentRecordingController(_sm, cam, _dir, () => op.Metadata, () => now[0]);
            op.Recording = rc;
            return (op, rec, now, cam, rc);
        }

        [Test]
        public void Recording_StartsWithTrial_StopsAtCompletion_AndIsNamedInEvaluation()
        {
            var (op, rec, now, cam, rc) = CreateRecordingSession();
            op.LoadSelectedPattern();
            RunToSetup(op, now);
            op.AddSubject("山田");
            Assert.AreEqual(0, cam.Started.Count, "nothing is recorded before the trial");

            op.StartTrial();
            Assert.AreEqual(RecordingStatus.Recording, rc.Status);
            Assert.AreEqual(Path.Combine(_dir, "videos", "S01-AR-T01.mp4"), cam.Started.Single());
            now[0] += 1; op.ForceAdvance();
            now[0] += 1; op.StepBack();
            Assert.AreEqual(RecordingStatus.Recording, rc.Status, "step back / force do not stop the recording");
            Assert.AreEqual(2.0, rc.ElapsedSec, 1e-9);
            FinishTrial(op, now);
            Assert.AreEqual(RecordingStatus.Off, rc.Status);
            Assert.AreEqual(1, cam.StopCount);
            Assert.AreEqual("S01-AR-T01.mp4", rc.LastResult.FileName);
            Assert.AreEqual(6.0, rc.LastResult.DurationSec, 1e-9, "includes the step back; 4 steps");
            Assert.IsFalse(rc.LastResult.FellBack);
            Assert.AreEqual("S01-AR-T01.mp4", rc.VideoFileFor("S01-AR-T01"));

            op.BeginEvaluation();
            op.SetResult(true);
            op.RecordEvaluation();
            List<string[]> eval = ExperimentCsv.Parse(ReadFile(ExperimentRecordStore.EvaluationFileName));
            Assert.AreEqual("S01-AR-T01.mp4", ExperimentCsv.Field(eval[1], ExperimentCsv.IndexHeader(eval[0]), "video_file"));
            rc.Dispose();
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Recording_ResetKeepsPartialVideo_AndFallbackOrFailureIsReported()
        {
            var (op, rec, now, cam, rc) = CreateRecordingSession();
            op.LoadSelectedPattern();
            RunToSetup(op, now);
            op.AddSubject("山田");
            op.StartTrial();
            now[0] += 3;
            op.ResetTrial();
            Assert.AreEqual(RecordingStatus.Off, rc.Status);
            Assert.IsTrue(rc.LastResult.WasReset);
            Assert.AreEqual("S01-AR-T01_reset.mp4", rc.LastResult.FileName);
            Assert.IsTrue(File.Exists(Path.Combine(_dir, "videos", "S01-AR-T01_reset.mp4")));
            Assert.IsFalse(File.Exists(Path.Combine(_dir, "videos", "S01-AR-T01.mp4")));
            Assert.AreEqual("", rc.VideoFileFor("S01-AR-T01"), "an aborted trial has no video for its evaluation");

            // 合成を頼んだが AR 表示だけになった
            cam.ForceActual = RecordingSource.VirtualOnly;
            rc.Settings.quality = RecordingQuality.High1080;
            op.StartCalibration(); op.ConfirmCalibration();
            RunToSetup(op, now);
            op.StartTrial();
            Assert.AreEqual(RecordingQuality.High1080, cam.LastQuality);
            Assert.AreEqual(Path.Combine(_dir, "videos", "S01-AR-T01.mp4"), cam.Started.Last(), "the reset file does not block the name");
            FinishTrial(op, now);
            Assert.IsTrue(rc.LastResult.FellBack);
            Assert.AreEqual(RecordingSource.VirtualOnly, rc.LastResult.Actual);

            // 録画を始められない
            cam.FailStart = true;
            op.ResetTrial();
            op.StartCalibration(); op.ConfirmCalibration();
            RunToSetup(op, now);
            op.StartTrial();
            Assert.AreEqual(RecordingStatus.Failed, rc.Status);
            Assert.AreEqual("camera busy", rc.LastError);
            Assert.AreEqual(OperatorStep.Running, op.Step, "the trial goes on without recording");

            // オフ・録画できない端末では録らない
            cam.FailStart = false;
            op.ResetTrial();
            rc.Settings.enabled = false;
            int before = cam.Started.Count;
            op.StartCalibration(); op.ConfirmCalibration();
            RunToSetup(op, now);
            op.StartTrial();
            Assert.AreEqual(before, cam.Started.Count);
            op.ResetTrial();
            rc.Settings.enabled = true;
            cam.IsAvailable = false;
            op.StartCalibration(); op.ConfirmCalibration();
            RunToSetup(op, now);
            op.StartTrial();
            Assert.AreEqual(before, cam.Started.Count);
            Assert.AreEqual(RecordingStatus.Off, rc.Status);
            rc.Dispose();
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Recording_HelperFunctions()
        {
            Directory.CreateDirectory(_dir);
            Assert.AreEqual(Path.Combine(_dir, "a.mp4"), ExperimentRecordingController.UniquePath(_dir, "a"));
            File.WriteAllText(Path.Combine(_dir, "a.mp4"), "");
            Assert.AreEqual(Path.Combine(_dir, "a_2.mp4"), ExperimentRecordingController.UniquePath(_dir, "a"));
            Assert.AreEqual(1.0, ExperimentRecordingController.EstimateHours((long)(ExperimentRecordingController.BytesPerSecond * 3600)), 1e-9);
            Assert.AreEqual(0, ExperimentRecordingController.EstimateHours(-1));
            Assert.Greater(StorageInfo.AvailableBytes(_dir), 0, "the temp drive has free space");
        }

        [Test]
        public void Panel_ShowsRecordingAndDrivesRecordingSettings()
        {
            var (op, rec, now, cam, rc) = CreateRecordingSession();
            op.LoadSelectedPattern();
            var canvasGo = Track(new GameObject("Canvas", typeof(Canvas)));
            ExperimentOperatorPanel panel = Track(new GameObject("Panel")).AddComponent<ExperimentOperatorPanel>();
            panel.Initialize(op, canvasGo.GetComponent<Canvas>());

            Assert.IsTrue(panel.Switches["rec_enabled"]);
            panel.Buttons["rec_source_1"].onClick.Invoke();
            Assert.AreEqual(RecordingSource.VirtualOnly, rc.Settings.source);
            panel.Buttons["rec_quality_1"].onClick.Invoke();
            Assert.AreEqual(RecordingQuality.High1080, rc.Settings.quality);
            panel.Buttons["rec_enabled"].onClick.Invoke();
            Assert.IsFalse(rc.Settings.enabled);
            Assert.IsFalse(panel.Switches["rec_enabled"]);
            panel.Buttons["rec_enabled"].onClick.Invoke();

            RunToSetup(op, now);
            op.AddSubject("山田");
            panel.Buttons["primary"].onClick.Invoke();
            Transform pill = canvasGo.transform.Find(ExperimentOperatorPanel.RootName + "/TopBar/RecPill");
            Assert.IsTrue(pill.gameObject.activeSelf, "recording pill while running");
            now[0] += 12;
            panel.RefreshAll();
            Assert.AreEqual("録画中 0:12", pill.Find("Text").GetComponent<Text>().text);

            for (int i = 0; i < 4; i++) { now[0] += 1; panel.Buttons["force"].onClick.Invoke(); }
            Assert.IsFalse(pill.gameObject.activeSelf);
            Transform row = canvasGo.transform.Find(ExperimentOperatorPanel.RootName + "/StepCard/Body/Body_Completed/Recording");
            Assert.IsTrue(row.gameObject.activeSelf);
            StringAssert.Contains("S01-AR-T01.mp4", row.Find("Text").GetComponent<Text>().text);
            StringAssert.Contains("0:16", row.Find("Text").GetComponent<Text>().text);
            rc.Dispose();
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Panel_EditInfoAndHistoryDialogs()
        {
            var (op, rec, now) = CreateSession();
            op.LoadSelectedPattern();
            var canvasGo = Track(new GameObject("Canvas", typeof(Canvas)));
            ExperimentOperatorPanel panel = Track(new GameObject("Panel")).AddComponent<ExperimentOperatorPanel>();
            panel.Initialize(op, canvasGo.GetComponent<Canvas>());
            RunToSetup(op, now);
            op.AddSubject("山田");
            panel.RefreshAll();

            panel.Buttons["subject_more_S01"].onClick.Invoke();
            panel.Buttons["menu_edit"].onClick.Invoke();
            Assert.IsTrue(panel.IsDialogOpen);
            panel.Inputs["info_age"].text = "24";
            panel.Inputs["info_xr"].text = "あり";
            panel.Buttons["dialog_ok"].onClick.Invoke();
            Assert.AreEqual("24", op.Store.Subjects.Find("S01").Age);
            Assert.AreEqual("あり", op.Store.Subjects.Find("S01").XrExperience);

            panel.Buttons["subject_more_S01"].onClick.Invoke();
            panel.Buttons["menu_history"].onClick.Invoke();
            Assert.IsTrue(panel.IsDialogOpen);
            Assert.AreEqual("閉じる", panel.Labels["dialog_cancel"].text);
            Assert.IsTrue(!panel.Buttons.TryGetValue("dialog_ok", out Button ok) || ok == null, "the history has only a close button");
            panel.Buttons["dialog_cancel"].onClick.Invoke();
            Assert.IsFalse(panel.IsDialogOpen);
            rec.Dispose();
            op.Dispose();
        }
    

        // ---------------- 紙ジェネレーターのパターン・自動の切り替え・練習・紙の比較条件 ----------------

        private static InstructionLibrary PaperLibrary()
        {
            string path = Path.Combine(Application.streamingAssetsPath, "Instructions", "paper_trials_standard24.json");
            var lib = new InstructionLibrary();
            InstructionParseResult r = lib.AddJson(File.ReadAllText(path, Encoding.UTF8), "paper_trials_standard24.json");
            CollectionAssert.IsEmpty(r.Errors, string.Join("\n", r.Errors));
            return lib;
        }

        [Test]
        public void PaperTrials_Json_Loads24EmptyBoardPatterns_WithGeneratorIdsAndCoordinates()
        {
            InstructionLibrary lib = PaperLibrary();
            Assert.AreEqual(24, lib.Count);
            const string idFormat = @"^PTN-L[1-3]-S(3|5|10|15)-[AB]-R(0|90)-M0$";
            foreach (InstructionPatternData p in lib.Patterns)
            {
                StringAssert.IsMatch(idFormat, p.patternId);
                Assert.IsFalse(p.HasInitialStones, "every trial starts from an empty board");
                Assert.AreEqual(p.stepCount, p.steps.Length);
                foreach (InstructionStep st in p.steps)
                {
                    bool corner = (st.col == 0 || st.col == 7) && (st.row == 0 || st.row == 7);
                    Assert.IsFalse(corner, $"{p.patternId} uses a corner {st.coord}");
                }
            }
            InstructionPatternData first = lib.GetById("PTN-L1-S3-A-R0-M0");
            Assert.AreEqual(1, first.difficulty);
            Assert.AreEqual("Lv.1 単色近傍", first.lvName);
            Assert.AreEqual("A", first.setCode);
            Assert.IsTrue(first.IsPractice);
            Assert.AreEqual(3, first.steps[0].col);
            Assert.AreEqual(2, first.steps[0].row);
            Assert.AreEqual("D3", first.steps[0].coord, "c=3, r=2 is D3 as on the paper sheet");
            Assert.AreEqual("B", first.steps[0].color);
            InstructionPatternData two = lib.GetById("PTN-L3-S3-A-R0-M0");
            Assert.AreEqual("W", two.steps[1].color, "two-colour patterns keep the white stones");
            Assert.AreEqual("Lv.1 単色近傍 ・ 3 手（練習）", ExperimentOperatorPanel.PatternSummary(first));
            Assert.AreEqual("Lv.2 単色分散 ・ 10 手（本番）", ExperimentOperatorPanel.PatternSummary(lib.GetById("PTN-L2-S10-B-R90-M0")));
        }

        [Test]
        public void NextInSequence_GoesPractice3_5_10_15_ThenNextLevel_InTheSameSet()
        {
            InstructionLibrary lib = PaperLibrary();
            string[] expected =
            {
                "PTN-L1-S3-A-R0-M0", "PTN-L1-S5-A-R0-M0", "PTN-L1-S10-A-R0-M0", "PTN-L1-S15-A-R0-M0",
                "PTN-L2-S3-A-R0-M0", "PTN-L2-S5-A-R0-M0", "PTN-L2-S10-A-R0-M0", "PTN-L2-S15-A-R0-M0",
                "PTN-L3-S3-A-R0-M0", "PTN-L3-S5-A-R0-M0", "PTN-L3-S10-A-R0-M0", "PTN-L3-S15-A-R0-M0"
            };
            InstructionPatternData p = lib.GetById(expected[0]);
            for (int i = 1; i < expected.Length; i++)
            {
                p = ExperimentOperator.NextInSequence(lib, p);
                Assert.AreEqual(expected[i], p?.patternId);
            }
            Assert.IsNull(ExperimentOperator.NextInSequence(lib, p), "nothing after Lv.3 15 steps");
            Assert.AreEqual("PTN-L1-S5-B-R90-M0", ExperimentOperator.NextInSequence(lib, lib.GetById("PTN-L1-S3-B-R90-M0")).patternId, "set B stays in set B");
        }

        [Test]
        public void FirstOfOtherSet_IsTheOtherSetsLevel1Practice()
        {
            InstructionLibrary lib = PaperLibrary();
            Assert.AreEqual("PTN-L1-S3-B-R90-M0", ExperimentOperator.FirstOfOtherSet(lib, lib.GetById("PTN-L3-S15-A-R0-M0")).patternId);
            Assert.AreEqual("PTN-L1-S3-A-R0-M0", ExperimentOperator.FirstOfOtherSet(lib, lib.GetById("PTN-L3-S15-B-R90-M0")).patternId);
            // 別のセットが無いとき (セットの無い 1 パターンだけ) は切り替えない。Operator_FullTrial_* のテストもこの前提で通る
        }

        /// <summary>本番の試行を評価・アンケートまで終えて次の試行へ (紙は「開始」「完了」、AR は「認識を待たず次へ」で進める)。</summary>
        private void RunMainTrialToTheNext(ExperimentOperator op, double[] now)
        {
            if (op.IsPaper)
            {
                Assert.AreEqual(OperatorStep.Setup, op.Step);
                now[0] += 1.0;
                Assert.IsTrue(op.PrimaryAction()); // 開始
                now[0] += 30.0;
                Assert.IsTrue(op.PrimaryAction()); // 完了
            }
            else
            {
                if (op.Step != OperatorStep.Setup) RunToSetup(op, now);
                Assert.IsTrue(op.StartTrial());
                FinishTrial(op, now);
            }
            Assert.IsTrue(op.BeginEvaluation());
            op.SetResult(true);
            Assert.IsTrue(op.PrimaryAction()); // 評価を記録
            Assert.AreEqual(OperatorStep.Survey, op.Step);
            op.SetAnswer(5);
            Assert.IsTrue(op.PrimaryAction()); // 回答を記録して次の試行へ
        }

        [Test]
        public void ArThenPaper_AfterTheLastArPattern_SwitchesToPaperWithTheOtherSet_AndStopsWhenBothAreDone()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L3-S15-A-R0-M0");
            RunToSetup(op, now);
            op.AddSubject("山田");
            RunMainTrialToTheNext(op, now);

            Assert.AreEqual(ExperimentOperator.PaperCondition, op.Metadata.condition, "AR done -> paper");
            Assert.IsTrue(op.IsPaper);
            Assert.AreEqual("PTN-L1-S3-B-R90-M0", _sm.Pattern.patternId, "the other set, from Lv.1 practice");
            Assert.AreEqual(OperatorStep.Setup, op.Step, "paper goes straight to the experiment ID");
            Assert.AreEqual("S01-PAPER-T02", op.Metadata.experimentId);

            // 紙も最後まで終えたら、両方の条件が済んだので AR へは戻らない
            Assert.IsTrue(op.SelectPattern("PTN-L3-S15-B-R90-M0"));
            RunMainTrialToTheNext(op, now);
            Assert.IsTrue(op.IsPaper, "both conditions done: no switch back");
            Assert.AreEqual("PTN-L3-S15-B-R90-M0", _sm.Pattern.patternId);
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void PaperThenAr_AfterTheLastPaperPattern_SwitchesToArWithTheOtherSet_FromCalibration()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L3-S15-A-R0-M0");
            Assert.IsTrue(op.SetCondition(ExperimentOperator.PaperCondition));
            Assert.IsTrue(op.PrimaryAction()); // 紙の試行を準備する
            op.AddSubject("佐藤");
            RunMainTrialToTheNext(op, now);

            Assert.AreEqual("AR", op.Metadata.condition, "paper done -> AR");
            Assert.IsFalse(_sm.ManualTiming);
            Assert.AreEqual("PTN-L1-S3-B-R90-M0", _sm.Pattern.patternId);
            Assert.AreEqual(OperatorStep.Calibration, op.Step, "glasses go back on: calibrate first");
            rec.Dispose();
            op.Dispose();
        }

        private (ExperimentOperator op, ExperimentLogRecorder rec, double[] now) CreatePaperSession(string firstPattern)
        {
            InstructionLibrary lib = PaperLibrary();
            Assert.IsTrue(lib.Select(firstPattern));
            double[] now = { 0 };
            var meta = new TrialMetadata { condition = "AR" };
            var op = new ExperimentOperator(_sm, lib, meta, () => now[0])
            {
                Store = new ExperimentRecordStore(_dir),
                WallClock = () => new DateTime(2026, 11, 28, 10, 0, 0)
            };
            var rec = new ExperimentLogRecorder(_sm, new FileTrialLogSink(_dir), () => new DateTime(2026, 11, 28, 10, 0, 0)) { Metadata = meta };
            op.Recorder = rec;
            op.LoadSelectedPattern();
            return (op, rec, now);
        }

        [Test]
        public void Practice_SkipsSurvey_AndPatternAutoAdvancesToTheMainTrial()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L1-S3-A-R0-M0");
            RunToSetup(op, now);
            op.AddSubject("山田");
            Assert.IsTrue(op.StartTrial());
            FinishTrial(op, now);
            Assert.IsTrue(op.BeginEvaluation());
            op.SetResult(true);
            Assert.IsTrue(op.SkipsSurvey, "practice (3 steps)");
            Assert.AreEqual("記録して次の試行へ", op.PrimaryActionLabel);
            Assert.IsTrue(op.PrimaryAction());
            Assert.AreEqual(OperatorStep.InitialBoardCheck, op.Step, "no survey after practice");
            Assert.IsFalse(File.Exists(Path.Combine(_dir, ExperimentRecordStore.QuestionnaireFileName)));
            Assert.AreEqual("PTN-L1-S5-A-R0-M0", _sm.Pattern.patternId, "practice 3 -> main 5");

            // 本番 (5 手) のあとはアンケートが出る
            RunToSetup(op, now);
            op.StartTrial();
            FinishTrial(op, now);
            op.BeginEvaluation();
            op.SetResult(true);
            Assert.IsFalse(op.SkipsSurvey);
            op.PrimaryAction();
            Assert.AreEqual(OperatorStep.Survey, op.Step);
            op.SetAnswer(5);
            op.PrimaryAction();
            Assert.AreEqual("PTN-L1-S10-A-R0-M0", _sm.Pattern.patternId, "main 5 -> 10");
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Paper_SkipsCameraChecks_TimesWithManualStartAndComplete_AndRecordsEverything()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L1-S5-A-R0-M0");
            Assert.IsTrue(op.SetCondition(ExperimentOperator.PaperCondition));
            Assert.IsTrue(op.IsPaper);
            Assert.AreEqual("紙の試行を準備する", op.PrimaryActionLabel);
            Assert.IsTrue(op.PrimaryAction());
            Assert.AreEqual(OperatorStep.Setup, op.Step, "no calibration and no empty-board check");

            _board.Set(3, 3, StoneColor.Black); // カメラに何が映っても無視する
            Feed(0, 1.0);
            Assert.AreEqual(OperatorStep.Setup, op.Step);
            op.AddSubject("佐藤");
            Assert.AreEqual("S01-PAPER-T01", op.Metadata.experimentId);
            Assert.AreEqual("開始（時間を測る）", op.PrimaryActionLabel);
            now[0] = 10.0;
            Assert.IsTrue(op.PrimaryAction());
            Assert.AreEqual(OperatorStep.Running, op.Step);
            Assert.AreEqual("完了（時間を止める）", op.PrimaryActionLabel);
            Assert.IsTrue(op.CanPrimaryAction);
            Feed(10.0, 12.0);
            Assert.AreEqual(OperatorStep.Running, op.Step, "board frames never complete a paper trial");
            now[0] = 42.5;
            Assert.AreEqual(32.5, op.ElapsedSec, 1e-6);
            Assert.IsTrue(op.PrimaryAction());
            Assert.AreEqual(OperatorStep.Completed, op.Step);
            Assert.IsTrue(op.LastTrial.IsManual);
            Assert.AreEqual(32.5, op.LastTrial.TotalTimeSec, 1e-6);
            Assert.AreEqual(0, op.LastTrial.Steps.Count);
            StringAssert.Contains(ExperimentCsv.ManualTimingNote, rec.LastLog.SummaryRow);
            StringAssert.Contains("S01-PAPER-T01", rec.LastLog.SummaryRow);
            Assert.IsTrue(rec.HasPendingTrial, "a paper trial waits for the error count from the evaluation");
            Assert.IsFalse(File.Exists(Path.Combine(_dir, FileTrialLogSink.SummaryFileName)));

            op.BeginEvaluation();
            Assert.IsTrue(op.EvaluatingManualTrial);
            op.AdjustPaperErrors(-1);
            Assert.AreEqual(0, op.Evaluation.PaperErrorCount, "never below 0");
            op.AdjustPaperErrors(+1);
            op.AdjustPaperErrors(+1);
            op.AdjustPaperErrors(+1);
            op.AdjustPaperErrors(-1);
            Assert.AreEqual(2, op.Evaluation.PaperErrorCount);
            op.SetResult(true);
            op.PrimaryAction();
            Assert.IsFalse(rec.HasPendingTrial);
            Assert.IsNull(op.LastRecordError);
            Assert.AreEqual("2", CsvValue(FileTrialLogSink.SummaryFileName, "total_errors"));
            StringAssert.Contains(ExperimentCsv.ManualErrorsCountedNote, CsvValue(FileTrialLogSink.SummaryFileName, "note"));
            Assert.AreEqual("2", CsvValue(ExperimentRecordStore.EvaluationFileName, "total_errors"));
            Assert.AreEqual(OperatorStep.Survey, op.Step, "main paper trials get the survey too");
            op.SetAnswer(4);
            op.PrimaryAction();
            Assert.AreEqual(OperatorStep.Setup, op.Step, "the next paper trial goes straight to the experiment ID");
            Assert.AreEqual("PTN-L1-S10-A-R0-M0", _sm.Pattern.patternId);
            Assert.AreEqual(2, op.Metadata.order);
            StringAssert.Contains("S01-PAPER-T01", ReadFile(ExperimentRecordStore.EvaluationFileName));
            StringAssert.Contains("S01-PAPER-T01", ReadFile(ExperimentRecordStore.QuestionnaireFileName));

            // AR に戻すと、グラスをかけ直すので位置合わせから
            Assert.IsTrue(op.SetCondition("AR"));
            Assert.AreEqual(OperatorStep.Calibration, op.Step);
            Assert.IsFalse(_sm.ManualTiming);
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Paper_ChosenDuringTheBoardCheck_JumpsToSetup_AndCannotChangeWhileRunning()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L2-S5-A-R0-M0");
            op.PrimaryAction();
            op.PrimaryAction();
            Assert.AreEqual(OperatorStep.InitialBoardCheck, op.Step);
            op.SetCondition("PAPER");
            Assert.AreEqual(OperatorStep.Setup, op.Step);
            op.AddSubject("山田");
            op.StartTrial();
            Assert.IsFalse(op.SetCondition("AR"), "locked while running");
            Assert.IsTrue(op.IsPaper);
            Assert.IsTrue(op.ForceAdvance(), "the override button completes a paper trial");
            Assert.AreEqual(OperatorStep.Completed, op.Step);
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Panel_PaperTrial_ShowsTimerAndACompleteButton()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L1-S5-A-R0-M0");
            var canvasGo = Track(new GameObject("Canvas", typeof(Canvas)));
            ExperimentOperatorPanel panel = Track(new GameObject("Panel")).AddComponent<ExperimentOperatorPanel>();
            panel.Initialize(op, canvasGo.GetComponent<Canvas>());
            Assert.AreEqual("比較条件（紙）", panel.Labels["cond_1"].text);

            panel.Buttons["primary"].onClick.Invoke(); // 位置合わせ
            panel.Buttons["primary"].onClick.Invoke(); // 空盤の確認
            Assert.AreEqual(OperatorStep.InitialBoardCheck, panel.ShownStep);
            panel.Buttons["cond_1"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.Setup, panel.ShownStep);
            Assert.AreEqual("PAPER", op.Metadata.condition);
            op.AddSubject("山田");
            panel.RefreshAll();
            Assert.AreEqual("開始（時間を測る）", panel.Labels["primary"].text);
            now[0] = 3.0;
            panel.Buttons["primary"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.Running, panel.ShownStep);
            Assert.AreEqual("完了（時間を止める）", panel.Labels["force"].text);
            Assert.IsFalse(panel.Buttons["back"].gameObject.activeSelf, "no step back on paper");
            now[0] = 15.0;
            panel.RefreshAll();
            panel.Buttons["force"].onClick.Invoke();
            Assert.AreEqual(OperatorStep.Completed, panel.ShownStep);
            Assert.AreEqual(12.0, op.LastTrial.TotalTimeSec, 1e-6);

            // 評価: 紙の試行だけ間違い数の行が出て、−/＋ で数が変わる
            op.BeginEvaluation();
            panel.RefreshAll();
            Assert.AreEqual(OperatorStep.Evaluation, panel.ShownStep);
            Transform row = canvasGo.GetComponentsInChildren<Transform>(true).First(t => t.name == "PaperErrors");
            Assert.IsTrue(row.gameObject.activeSelf);
            panel.Buttons["paper_err_plus"].onClick.Invoke();
            panel.Buttons["paper_err_plus"].onClick.Invoke();
            panel.Buttons["paper_err_minus"].onClick.Invoke();
            Assert.AreEqual(1, op.Evaluation.PaperErrorCount);
            Assert.IsTrue(row.GetComponentsInChildren<Text>(true).Any(t => t.text == "1"));
            rec.Dispose();
            op.Dispose();
        }

        [Test]
        public void Panel_EmptyBoardCheck_ListsStonesToTakeAway()
        {
            var (op, rec, now) = CreatePaperSession("PTN-L1-S5-A-R0-M0");
            var canvasGo = Track(new GameObject("Canvas", typeof(Canvas)));
            ExperimentOperatorPanel panel = Track(new GameObject("Panel")).AddComponent<ExperimentOperatorPanel>();
            panel.Initialize(op, canvasGo.GetComponent<Canvas>());
            panel.Buttons["primary"].onClick.Invoke();
            Assert.AreEqual("位置OK・空盤の確認へ", panel.Labels["primary"].text);
            panel.Buttons["primary"].onClick.Invoke();
            _board.Set(3, 2, StoneColor.Black);
            _board.Set(4, 4, StoneColor.White);
            Feed(0, 0.2);
            panel.RefreshAll();
            Transform body = canvasGo.GetComponentsInChildren<Transform>(true).First(t => t.name == "Body_InitialBoardCheck");
            Text[] texts = body.GetComponentsInChildren<Text>(true);
            Assert.IsTrue(texts.Any(t => t.text == "石が 2 個残っています"));
            Assert.IsTrue(texts.Any(t => t.text == "黒石をとる"));
            Assert.IsTrue(texts.Any(t => t.text == "白石をとる"));
            Assert.IsFalse(texts.Any(t => t.text.Contains("を置く")), "never asks to place stones");

            _board.Set(3, 2, StoneColor.None);
            _board.Set(4, 4, StoneColor.None);
            Feed(0.3, 0.8);
            Assert.AreEqual(OperatorStep.Setup, op.Step, "an empty board moves on by itself");
            rec.Dispose();
            op.Dispose();
        }
    }
}
