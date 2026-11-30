using System;

namespace AROthello.Experiment
{
    /// <summary>
    /// 作業指示書ジェネレーターが出力する JSON (JsonUtility 互換) のデータモデル。
    /// フィールド名は JSON のキー名と一致させる必要があるため変更しないこと。
    /// </summary>
    [Serializable]
    public class InstructionStone
    {
        /// <summary>列 (0..7, 0 = A)</summary>
        public int col;
        /// <summary>行 (0..7, 0 = 1)</summary>
        public int row;
        /// <summary>表記用座標 (例: "D3")。空なら検証を省略する。</summary>
        public string coord;
        /// <summary>"B" (黒) または "W" (白)</summary>
        public string color;
    }

    /// <summary>手順 1 手分。</summary>
    [Serializable]
    public class InstructionStep
    {
        /// <summary>手順番号 (0 または 1 始まりの連番)</summary>
        public int step;
        public int col;
        public int row;
        public string coord;
        public string color;
    }

    /// <summary>単一パターン JSON。</summary>
    [Serializable]
    public class InstructionPatternData
    {
        public string patternId;
        /// <summary>難易度 (1..3)</summary>
        public int difficulty;
        /// <summary>手数 (steps の要素数と一致すること)</summary>
        public int stepCount;
        /// <summary>Lv.3 用のダミー石 (実験開始前に盤上にあるべき石)。無い場合は空配列。</summary>
        public InstructionStone[] initialStones = new InstructionStone[0];
        public InstructionStep[] steps = new InstructionStep[0];

        // ---- 紙ジェネレーター (paper_trials_*.json) 由来の情報。旧形式の JSON では空 ----
        /// <summary>難易度の名前 (例: "Lv.1 単色近傍")</summary>
        public string lvName = "";
        /// <summary>セット ("A" / "B")</summary>
        public string setCode = "";
        /// <summary>回転 (0 / 90)</summary>
        public int rotDeg;
        /// <summary>鏡映 (0 / 1)</summary>
        public int mirror;

        public bool HasInitialStones => initialStones != null && initialStones.Length > 0;

        /// <summary>練習試行の手数 (この手数のパターンは練習として扱い、直後アンケートをとばす)。</summary>
        public const int PracticeStepCount = 3;

        /// <summary>練習試行か (3 手)。</summary>
        public bool IsPractice => stepCount <= PracticeStepCount;

        /// <summary>画面用の難易度名 (lvName が無ければ "Lv.n")。</summary>
        public string LevelName => string.IsNullOrWhiteSpace(lvName) ? $"Lv.{difficulty}" : lvName;

        public override string ToString()
        {
            return $"{patternId} (Lv.{difficulty}, {stepCount} steps)";
        }
    }

    /// <summary>紙ジェネレーターの 1 手 (c = 列 0..7, r = 行 0..7, col = 色 "B"/"W")。</summary>
    [Serializable]
    public class PaperTrialStep
    {
        public int c;
        public int r;
        public string col;
    }

    /// <summary>紙ジェネレーターが出力する 1 枚分 (paper_trials_*.json はこの配列)。</summary>
    [Serializable]
    public class PaperTrialData
    {
        public string mode;
        public string patternId;
        public int lv;
        public string lvName;
        public int stepCount;
        public string setCode;
        public int rotDeg;
        public int mirror;
        public string source;
        public PaperTrialStep[] steps = new PaperTrialStep[0];

        /// <summary>実験用のパターンに変換する (全試行 空盤スタート = 初期石なし)。</summary>
        public InstructionPatternData ToPattern()
        {
            var p = new InstructionPatternData
            {
                patternId = patternId,
                difficulty = lv,
                stepCount = stepCount,
                lvName = lvName ?? "",
                setCode = setCode ?? "",
                rotDeg = rotDeg,
                mirror = mirror,
                initialStones = new InstructionStone[0],
                steps = new InstructionStep[steps != null ? steps.Length : 0]
            };
            for (int i = 0; i < p.steps.Length; i++)
            {
                PaperTrialStep s = steps[i];
                p.steps[i] = s == null ? null : new InstructionStep
                {
                    step = i + 1,
                    col = s.c,
                    row = s.r,
                    coord = BoardCoord.ToCoord(s.c, s.r),
                    color = s.col
                };
            }
            return p;
        }
    }

    /// <summary>JsonUtility はトップレベルの配列を読めないので、{"items": [...]} に包んで読む。</summary>
    [Serializable]
    public class PaperTrialList
    {
        public PaperTrialData[] items = new PaperTrialData[0];
    }

    /// <summary>一括パック JSON。</summary>
    [Serializable]
    public class InstructionPackData
    {
        public string packId;
        public InstructionPatternData[] patterns = new InstructionPatternData[0];
    }
}
