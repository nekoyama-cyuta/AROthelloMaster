#include <opencv2/core.hpp>
#include <opencv2/imgproc.hpp>
#include <opencv2/calib3d.hpp>
#include <algorithm>
#include <vector>
#include <cmath>
#include <cstring>

#if defined(_WIN32) || defined(_WIN64)
#define EXPORT_API __declspec(dllexport)
#else
#define EXPORT_API __attribute__((visibility("default")))
#endif

namespace {

// 64マスの直近 HSV 統計キャッシュ (動的キャリブレーション用)
static float s_lastCellValues[64];
static float s_lastCellSaturations[64];
static float s_lastCellHues[64];
static float s_lastCellGreen[64];   // 各マス上半分の緑の割合 (G - max(R, B)) / 輝度
static float s_lastFeltGreen = 0.0f; // 盤の緑の割合の基準
static float s_lastGreenCut = 0.0f;  // これより緑の割合が小さい画素は緑でない
static int s_lastOccludedCells = 0;  // 手がかかっていたマスの数 (1 以上ならそのフレームは使わない)
static float s_lastFeltBright = 0.0f; // 空きマスの明るさ (中央値)
static float s_lastNearHandFrac = 0.0f; // 盤の内側と外周の余白にある手の画素の割合
static float s_handMarginCells = 0.4f;  // 手を探す範囲の、盤の外への余白 (マス単位。OthelloCv_SetHandCheckMargin で変える)
static float s_lastGridRowShift = 0.0f; // 線に合わせたマス目が、緑の輪郭からずれていた量 (マス単位、負 = 奥の段が隠れていた)
static float s_lastGridColShift = 0.0f;
static int s_lastGridFitted = 0;        // 1 = 線に合わせられた, 0 = 線が見えず緑の輪郭のまま
static bool s_hasCellStats = false;

// 4隅の座標を並べ替え (0:左上, 1:右上, 2:右下, 3:左下)
void SortCorners(const std::vector<cv::Point>& pts, cv::Point2f outCorners[4]) {
    std::vector<cv::Point> sorted = pts;
    std::sort(sorted.begin(), sorted.end(), [](const cv::Point& a, const cv::Point& b) {
        return (a.x + a.y) < (b.x + b.y);
    });

    outCorners[0] = cv::Point2f(static_cast<float>(sorted[0].x), static_cast<float>(sorted[0].y));
    outCorners[2] = cv::Point2f(static_cast<float>(sorted[3].x), static_cast<float>(sorted[3].y));

    if ((sorted[1].x - sorted[1].y) > (sorted[2].x - sorted[2].y)) {
        outCorners[1] = cv::Point2f(static_cast<float>(sorted[1].x), static_cast<float>(sorted[1].y));
        outCorners[3] = cv::Point2f(static_cast<float>(sorted[2].x), static_cast<float>(sorted[2].y));
    } else {
        outCorners[1] = cv::Point2f(static_cast<float>(sorted[2].x), static_cast<float>(sorted[2].y));
        outCorners[3] = cv::Point2f(static_cast<float>(sorted[1].x), static_cast<float>(sorted[1].y));
    }
}

// 盤に描かれたマスの線 (暗い線) の位置から、境目の位置 offset + k * pitch (k = 0..8) を求める。
// profile は「明るさ - 周りの平均」を行 (または列) ごとに中央値にしたもので、線のところが負になる。
struct GridFit {
    float offset;
    float pitch;
    float score; // 線の位置での profile の平均。負に大きいほど線にぴったり合っている
    bool ok;
};

GridFit FitGridLines(const std::vector<float>& profile, float nominalCell) {
    const int L = static_cast<int>(profile.size());
    GridFit best{0.0f, L / 8.0f, 1e9f, false};
    auto sample = [&](float pos) {
        int i = static_cast<int>(std::floor(pos));
        if (i >= L - 1) return profile[L - 1];
        float t = pos - static_cast<float>(i);
        return profile[i] * (1.0f - t) + profile[i + 1] * t;
    };
    for (float p = nominalCell * 0.88f; p <= nominalCell * 1.16f + 1e-3f; p += 0.25f) {
        for (float o = -p / 2.0f; o < p / 2.0f; o += 0.25f) {
            float end = o + 8.0f * p;
            // マス目は見えている緑をすべて覆い、はみ出しは合わせて半マスほどまで
            // (枠が外側の段を隠すことはあっても、緑が増えることはない)
            if (o > 4.0f || end < L - 4.0f || (-o) + (end - L) > 0.6f * p) continue;
            float s = 0.0f;
            int n = 0;
            for (int k = 0; k <= 8; ++k) {
                float pos = o + k * p;
                if (pos < 3.0f || pos > L - 4.0f) continue;
                s += sample(pos);
                ++n;
            }
            if (n < 6) continue;
            s /= static_cast<float>(n);
            if (s < best.score) best = GridFit{o, p, s, true};
        }
    }
    return best;
}

// 行 (axis = 0) または列 (axis = 1) ごとの中央値
std::vector<float> MedianProfile(const cv::Mat& m, int axis) {
    int n = axis == 0 ? m.rows : m.cols;
    int len = axis == 0 ? m.cols : m.rows;
    std::vector<float> out(n), buf(len);
    for (int i = 0; i < n; ++i) {
        for (int j = 0; j < len; ++j) buf[j] = axis == 0 ? m.at<float>(i, j) : m.at<float>(j, i);
        std::nth_element(buf.begin(), buf.begin() + len / 2, buf.end());
        out[i] = buf[len / 2];
    }
    return out;
}

// BGR 画像に対するオセロ盤面認識 & 描画の共通処理
int ProcessBgrImage(
    cv::Mat& bgr,
    int procW,
    int procH,
    int* outBoard,
    float* outCorners,
    unsigned char* outDebugPixels,
    int warpSize,
    int minAreaThreshold,
    int blackThreshold,
    int whiteThreshold,
    int transparentBg = 0
) {
    if (warpSize <= 0) warpSize = 400;
    if (minAreaThreshold <= 0) minAreaThreshold = 5000;
    if (blackThreshold <= 0) blackThreshold = 65;
    if (whiteThreshold <= 0) whiteThreshold = 165;

    // 1. HSV 変換 & 緑色マスク抽出 (オセロ盤のフェルト緑)
    cv::Mat hsv;
    cv::cvtColor(bgr, hsv, cv::COLOR_BGR2HSV);

    // XREAL のカメラでは盤の緑が青寄り (色相 80 前後) に写るが、上限を 95 まで広げると
    // 枠の内側の壁 (青みのある黒) まで緑に入り、盤の四隅がずれた (録画で 7 px)。上限は 85 のままにする。
    cv::Mat mask;
    cv::inRange(hsv, cv::Scalar(35, 50, 50), cv::Scalar(85, 255, 255), mask);

    cv::Mat morphKernel = cv::getStructuringElement(cv::MORPH_RECT, cv::Size(5, 5));
    cv::morphologyEx(mask, mask, cv::MORPH_CLOSE, morphKernel);

    // 2. 輪郭抽出
    std::vector<std::vector<cv::Point>> contours;
    cv::findContours(mask, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);

    std::vector<cv::Point> bestQuad;
    double maxArea = static_cast<double>(minAreaThreshold);

    for (const auto& cnt : contours) {
        // 斜めから見ると、端の列に置いた石が緑の輪郭を内側に削り、四角形として見つからなくなる。
        // 凸包で削れた部分を埋めてから四角形に近似する。
        std::vector<cv::Point> hull;
        cv::convexHull(cnt, hull);
        double perimeter = cv::arcLength(hull, true);
        std::vector<cv::Point> approx;
        cv::approxPolyDP(hull, approx, perimeter * 0.03, true);

        if (approx.size() == 4 && cv::isContourConvex(approx)) {
            double area = cv::contourArea(approx);
            if (area > maxArea) {
                maxArea = area;
                bestQuad = approx;
            }
        }
    }

    // デバッグ用 RGBA 画像の作成 (transparentBg == 1 の場合は完全透明背景)
    cv::Mat debugImg;
    if (transparentBg) {
        debugImg = cv::Mat::zeros(procH, procW, CV_8UC4);
    } else {
        cv::cvtColor(bgr, debugImg, cv::COLOR_BGR2RGBA);
    }

    if (bestQuad.size() != 4) {
        // 未検出時: 盤面クリア
        std::fill_n(outBoard, 64, 0);

        if (outDebugPixels != nullptr) {
            // Canny エッジ検出 (シアン色合成)
            cv::Mat gray;
            cv::cvtColor(bgr, gray, cv::COLOR_BGR2GRAY);
            cv::Mat edges;
            cv::Canny(gray, edges, 50, 150);

            for (int y = 0; y < procH; ++y) {
                const unsigned char* edgePtr = edges.ptr<unsigned char>(y);
                unsigned char* debugPtr = debugImg.ptr<unsigned char>(y);
                for (int x = 0; x < procW; ++x) {
                    if (edgePtr[x] > 0) {
                        debugPtr[x * 4 + 0] = 0;   // R
                        debugPtr[x * 4 + 1] = 255; // G
                        debugPtr[x * 4 + 2] = 255; // B
                        debugPtr[x * 4 + 3] = 255; // A
                    }
                }
            }

            // 緑色輪郭があれば描画
            if (!contours.empty()) {
                cv::drawContours(debugImg, contours, -1, cv::Scalar(0, 255, 0, 255), 2);
            }

            std::memcpy(outDebugPixels, debugImg.data, procW * procH * 4);
        }

        return 0;
    }

    // 3. 4隅の並べ替え & パース変換
    cv::Point2f srcCorners[4];
    SortCorners(bestQuad, srcCorners);

    for (int i = 0; i < 4; ++i) {
        outCorners[i * 2 + 0] = srcCorners[i].x;
        outCorners[i * 2 + 1] = srcCorners[i].y;
    }

    cv::Point2f dstCorners[4] = {
        cv::Point2f(0.0f, 0.0f),
        cv::Point2f(static_cast<float>(warpSize), 0.0f),
        cv::Point2f(static_cast<float>(warpSize), static_cast<float>(warpSize)),
        cv::Point2f(0.0f, static_cast<float>(warpSize))
    };

    cv::Mat M = cv::getPerspectiveTransform(srcCorners, dstCorners);
    cv::Mat warped;
    cv::warpPerspective(bgr, warped, M, cv::Size(warpSize, warpSize));

    // 4. 8x8 マス分割 & 石の判定
    //
    // 以前はマスの明るさの平均を、盤全体で 1 つのしきい値と比べていた。斜めから見ると
    //   - 盤の緑の明るさが奥と手前で大きく変わり (例: 61〜93)、黒石 (38〜52) と重なる
    //   - 石の上面が奥にずれ、手前に石の側面 (黒石なら白い下半分) が見えて、マスの下側に混ざる
    // ため、どのしきい値でも黒石の見落としか空きマスの誤検出が起きた。
    // そこで各マスの「上半分 (画像の上 = カメラから見て奥)」だけを画素ごとに見る。
    //   - マス目の位置: 斜めから見ると枠が奥の段を一部隠すため、緑の輪郭の四隅から割ると
    //     マス目が手前にずれる (実機の録画で奥の段は 0.4 マス分)。そこで盤に描かれた線の位置に
    //     合わせ直し、判定に使う範囲は見えている緑の中だけにする (FitGridLines)。
    //   - 緑の割合 gn = (G - max(R, B)) / max(輝度, MIN_DENOM)。影で暗くなっても値がほぼ変わらない。
    //   - 盤の緑の基準 = その段と前後の段のマスの gn 平均の上位 25% の値 (奥ほど緑の割合が下がるため段ごと)。
    //   - 緑の画素 = gn が基準の GREEN_RATIO 倍より大きい画素。緑の画素が半分に満たないマスが石。
    //   - 手の画素 = gn < HAND_GN かつ G - max(R, B) < HAND_EXG (肌は赤、手袋は青が強い)。
    //     黒石はカメラで少し青く写る (G - B が -5 前後) ので、HAND_EXG は -15 にしている。
    //     手の画素が HAND_FRAC を超えるマスがあれば、そのフレームは手がかかっているとして使わない (outInfo で知らせる)。
    //   - 盤の内側と外周の余白 (盤の平面で 0.4 マス。変えられる) に手の画素が NEAR_HAND_FRAC を超えてあるフレームも使わない。
    //     手が盤の角や手前の縁にかかると、緑の輪郭が縮んだまま四角形として見つかり、マス目が歪むため。
    //   - 白か黒か: マスの緑でない画素の暗い方から 30% の明るさを、周り 3x3 マスの緑の画素の明るさ
    //     (同じ影の中) と比べ、WHITE_RATIO 倍より明るければ白。平均だと黒石の白い側面が混ざって明るくなる。
    //     周りに緑が少なければ同じ列、それも無ければ盤全体と比べる。
    // blackThreshold / whiteThreshold は互換のために受け取るが、もう使わない。
    (void)blackThreshold;
    (void)whiteThreshold;
    const float GREEN_RATIO = 0.4f;
    const float WHITE_RATIO = 1.3f;
    const float STONE_DARK_PERCENTILE = 0.3f;
    const float MIN_DENOM = 20.0f;
    const float STONE_GREEN_FRAC = 0.5f;
    const float HAND_GN = -0.12f;
    const float HAND_EXG = -15.0f;
    const float HAND_FRAC = 0.15f;
    const float NEAR_HAND_FRAC = 0.001f;
    const float GRID_FIT_MAX_SCORE = -1.0f; // これより線が薄ければ合わせ直さない
    const int MIN_FELT_PIXELS = 200;

    int cellSize = warpSize / 8;
    int margin = cellSize / 8;

    // 4a. マス目を盤の線に合わせ直す
    // 奥の縁は四隅のぶれが一番大きく (奥の 1 px が盤上では数 px)、枠が入りやすいので 15 px 内側から使う
    const double topEdge = 15.0 * warpSize / 400.0;
    int visX0 = 0, visX1 = warpSize, visY0 = static_cast<int>(topEdge), visY1 = warpSize;
    cv::Mat boardM = M;
    {
        cv::Mat warpedF0;
        warped.convertTo(warpedF0, CV_32FC3);
        std::vector<cv::Mat> ch0;
        cv::split(warpedF0, ch0);
        cv::Mat v0 = (ch0[0] + ch0[1] + ch0[2]) / 3.0f;
        cv::Mat local;
        cv::blur(v0, local, cv::Size(21, 21));
        cv::Mat hp = v0 - local;
        float nominal = warpSize / 8.0f;
        GridFit rowFit = FitGridLines(MedianProfile(hp, 0), nominal);
        GridFit colFit = FitGridLines(MedianProfile(hp, 1), nominal);
        bool fitted = rowFit.ok && colFit.ok && rowFit.score < GRID_FIT_MAX_SCORE && colFit.score < GRID_FIT_MAX_SCORE;
        s_lastGridFitted = fitted ? 1 : 0;
        s_lastGridRowShift = fitted ? rowFit.offset / rowFit.pitch : 0.0f;
        s_lastGridColShift = fitted ? colFit.offset / colFit.pitch : 0.0f;
        if (fitted) {
            double sx = warpSize / (8.0 * colFit.pitch);
            double sy = warpSize / (8.0 * rowFit.pitch);
            cv::Mat A = (cv::Mat_<double>(3, 3) << sx, 0.0, -colFit.offset * sx,
                                                   0.0, sy, -rowFit.offset * sy,
                                                   0.0, 0.0, 1.0);
            boardM = A * M;
            cv::warpPerspective(bgr, warped, boardM, cv::Size(warpSize, warpSize));
            // 緑の輪郭が覆っていた範囲 (= 見えている緑)。縁は四隅のぶれを見込んで少し内側にする
            double edge = 8.0 * warpSize / 400.0;
            visX0 = static_cast<int>(-colFit.offset * sx + edge);
            visX1 = static_cast<int>((warpSize - colFit.offset) * sx - edge);
            visY0 = static_cast<int>(-rowFit.offset * sy + std::max(edge, topEdge));
            visY1 = static_cast<int>((warpSize - rowFit.offset) * sy - edge);
        }
    }

    cv::Mat warpedF;
    warped.convertTo(warpedF, CV_32FC3);
    std::vector<cv::Mat> ch;
    cv::split(warpedF, ch); // B, G, R
    cv::Mat exg = ch[1] - cv::max(ch[0], ch[2]);
    cv::Mat brightnessMap = (ch[0] + ch[1] + ch[2]) / 3.0f;
    cv::Mat greenRatio = exg / cv::max(brightnessMap, MIN_DENOM);

    cv::Mat warpedHsv;
    cv::cvtColor(warped, warpedHsv, cv::COLOR_BGR2HSV);

    auto clampRect = [&](int x0, int y0, int x1, int y1) {
        x0 = std::max(0, std::min(x0, warpSize - 1));
        y0 = std::max(0, std::min(y0, warpSize - 1));
        x1 = std::max(x0 + 1, std::min(x1, warpSize));
        y1 = std::max(y0 + 1, std::min(y1, warpSize));
        return cv::Rect(x0, y0, x1 - x0, y1 - y0);
    };
    // マスの上半分。見えていない部分 (枠に隠れた奥の段の上側など) は除く
    auto upperRoi = [&](int x, int y) {
        int y0 = std::max(y * cellSize + margin, visY0);
        int y1 = std::min({y0 + cellSize / 2 - margin, (y + 1) * cellSize - margin, visY1});
        if (y1 - y0 < 6) y0 = std::max(0, y1 - 6);
        int x0 = std::max(x * cellSize + margin, visX0);
        int x1 = std::min((x + 1) * cellSize - margin, visX1);
        if (x1 - x0 < 6) x0 = std::max(0, x1 - 6);
        return clampRect(x0, y0, x1, y1);
    };
    auto cellRoi = [&](int x, int y) {
        int rx = x * cellSize + margin;
        int ry = y * cellSize + margin;
        return clampRect(rx, ry, rx + cellSize - margin * 2, ry + cellSize - margin * 2);
    };

    float cellGn[64];
    for (int y = 0; y < 8; ++y) {
        for (int x = 0; x < 8; ++x) {
            cv::Rect roi = upperRoi(x, y);
            int idx = y * 8 + x;
            cellGn[idx] = static_cast<float>(cv::mean(greenRatio(roi))[0]);
            cv::Scalar meanHsv = cv::mean(warpedHsv(roi));
            s_lastCellHues[idx] = static_cast<float>(meanHsv[0]);        // H: 0..180
            s_lastCellSaturations[idx] = static_cast<float>(meanHsv[1]); // S: 0..255
            s_lastCellValues[idx] = static_cast<float>(cv::mean(brightnessMap(roi))[0]); // 輝度: 0..255
            s_lastCellGreen[idx] = cellGn[idx];
        }
    }

    float sortedGn[64];
    std::memcpy(sortedGn, cellGn, sizeof(sortedGn));
    std::nth_element(sortedGn, sortedGn + 47, sortedGn + 64);
    float feltGn = sortedGn[47];
    float greenCut = GREEN_RATIO * feltGn;

    // 斜めから見ると、盤の緑の割合は奥ほど下がる (録画で手前 0.45、奥 0.22)。盤全体の基準だと
    // 奥の段の空きマスが緑の下限に近づくので、緑かどうかはその段と前後の段の基準で決める。
    cv::Mat greenMask(warpSize, warpSize, CV_8UC1);
    for (int y = 0; y < 8; ++y) {
        std::vector<float> near;
        for (int yy = std::max(0, y - 1); yy <= std::min(7, y + 1); ++yy)
            for (int xx = 0; xx < 8; ++xx) near.push_back(cellGn[yy * 8 + xx]);
        std::sort(near.begin(), near.end());
        float rowCut = GREEN_RATIO * near[(3 * near.size()) / 4 - 1];
        int r0 = y * cellSize;
        int r1 = y == 7 ? warpSize : (y + 1) * cellSize;
        cv::Mat band = greenMask.rowRange(r0, r1);
        cv::compare(greenRatio.rowRange(r0, r1), rowCut, band, cv::CMP_GT); // 255 / 0
    }
    cv::Mat handMask = (greenRatio < HAND_GN) & (exg < HAND_EXG);       // 255 / 0
    cv::Mat notGreen = ~greenMask;

    bool isStone[64];
    float stoneBright[64];
    double feltSum[64];
    int feltCount[64];
    int occludedCells = 0;
    std::vector<float> darkBuf;
    darkBuf.reserve(cellSize * cellSize);
    for (int y = 0; y < 8; ++y) {
        for (int x = 0; x < 8; ++x) {
            int idx = y * 8 + x;
            cv::Rect up = upperRoi(x, y);
            double area = static_cast<double>(up.area());
            double greenFrac = cv::countNonZero(greenMask(up)) / area;
            double handFrac = cv::countNonZero(handMask(up)) / area;
            if (handFrac > HAND_FRAC) occludedCells++;
            isStone[idx] = greenFrac < STONE_GREEN_FRAC;

            // 緑でない画素の、暗い方から 30% の明るさ
            darkBuf.clear();
            for (int py = up.y; py < up.y + up.height; ++py) {
                const float* bRow = brightnessMap.ptr<float>(py);
                const unsigned char* ngRow = notGreen.ptr<unsigned char>(py);
                for (int px = up.x; px < up.x + up.width; ++px) {
                    if (ngRow[px]) darkBuf.push_back(bRow[px]);
                }
            }
            if (darkBuf.empty()) {
                stoneBright[idx] = static_cast<float>(cv::mean(brightnessMap(up))[0]);
            } else {
                float pos = STONE_DARK_PERCENTILE * static_cast<float>(darkBuf.size() - 1);
                size_t i = static_cast<size_t>(pos);
                std::nth_element(darkBuf.begin(), darkBuf.begin() + i, darkBuf.end());
                float v = darkBuf[i];
                if (i + 1 < darkBuf.size()) {
                    float next = *std::min_element(darkBuf.begin() + i + 1, darkBuf.end());
                    v += (next - v) * (pos - static_cast<float>(i));
                }
                stoneBright[idx] = v;
            }

            cv::Rect whole = cellRoi(x, y);
            feltCount[idx] = cv::countNonZero(greenMask(whole));
            feltSum[idx] = feltCount[idx] > 0 ? cv::mean(brightnessMap(whole), greenMask(whole))[0] * feltCount[idx] : 0.0;
        }
    }

    double boardFeltSum = 0.0;
    int boardFeltCount = 0;
    for (int i = 0; i < 64; ++i) { boardFeltSum += feltSum[i]; boardFeltCount += feltCount[i]; }
    float boardFelt = boardFeltCount > 0 ? static_cast<float>(boardFeltSum / boardFeltCount) : 100.0f;

    for (int y = 0; y < 8; ++y) {
        for (int x = 0; x < 8; ++x) {
            int idx = y * 8 + x;
            if (!isStone[idx]) { outBoard[idx] = 0; continue; }

            double s = 0.0; int n = 0;
            for (int yy = std::max(0, y - 1); yy <= std::min(7, y + 1); ++yy)
                for (int xx = std::max(0, x - 1); xx <= std::min(7, x + 1); ++xx) { s += feltSum[yy * 8 + xx]; n += feltCount[yy * 8 + xx]; }
            float ref;
            if (n >= MIN_FELT_PIXELS) {
                ref = static_cast<float>(s / n);
            } else {
                double rs = 0.0; int rn = 0;
                for (int xx = 0; xx < 8; ++xx) { rs += feltSum[y * 8 + xx]; rn += feltCount[y * 8 + xx]; }
                ref = rn >= MIN_FELT_PIXELS ? static_cast<float>(rs / rn) : boardFelt;
            }
            outBoard[idx] = (stoneBright[idx] > ref * WHITE_RATIO) ? 2 : 1; // White : Black
        }
    }

    // 4b. 盤の内側と、そのすぐ外の余白 (盤の平面で外周 s_handMarginCells マス) にある手。
    // 余白は盤の線に合わせたマス目で測るので、奥でも手前でも同じ幅になる。机や Beam Pro など、
    // 盤の外に置いた物で判定が止まらないよう、余白は枠のあたりまでにとどめる。
    float nearHandFrac = 0.0f;
    {
        float mp = s_handMarginCells * cellSize;
        std::vector<cv::Point2f> boardPts = {
            cv::Point2f(-mp, -mp),
            cv::Point2f(warpSize + mp, -mp),
            cv::Point2f(warpSize + mp, warpSize + mp),
            cv::Point2f(-mp, warpSize + mp)
        };
        std::vector<cv::Point2f> imgPts;
        cv::perspectiveTransform(boardPts, imgPts, boardM.inv());
        float limit = 4.0f * std::max(bgr.cols, bgr.rows);
        std::vector<cv::Point> grown(4);
        for (int i = 0; i < 4; ++i) {
            float gx = std::max(-limit, std::min(limit, imgPts[i].x));
            float gy = std::max(-limit, std::min(limit, imgPts[i].y));
            grown[i] = cv::Point(static_cast<int>(gx), static_cast<int>(gy));
        }
        cv::Rect bb = cv::boundingRect(grown) & cv::Rect(0, 0, bgr.cols, bgr.rows);
        if (bb.area() > 0) {
            cv::Mat area = cv::Mat::zeros(bb.size(), CV_8UC1);
            std::vector<cv::Point> shifted(4);
            for (int i = 0; i < 4; ++i) shifted[i] = grown[i] - bb.tl();
            cv::fillPoly(area, std::vector<std::vector<cv::Point>>{ shifted }, cv::Scalar(255));

            cv::Mat regionF;
            bgr(bb).convertTo(regionF, CV_32FC3);
            std::vector<cv::Mat> rc;
            cv::split(regionF, rc);
            cv::Mat rExg = rc[1] - cv::max(rc[0], rc[2]);
            cv::Mat rV = (rc[0] + rc[1] + rc[2]) / 3.0f;
            cv::Mat rGn = rExg / cv::max(rV, MIN_DENOM);
            cv::Mat nearHand = (rGn < HAND_GN) & (rExg < HAND_EXG) & area;
            cv::morphologyEx(nearHand, nearHand, cv::MORPH_OPEN,
                             cv::getStructuringElement(cv::MORPH_RECT, cv::Size(3, 3))); // ばらばらの画素は除く
            int areaPixels = cv::countNonZero(area);
            nearHandFrac = areaPixels > 0 ? static_cast<float>(cv::countNonZero(nearHand)) / areaPixels : 0.0f;
        }
    }

    s_lastFeltGreen = feltGn;
    s_lastGreenCut = greenCut;
    s_lastFeltBright = boardFelt;
    s_lastOccludedCells = occludedCells;
    s_lastNearHandFrac = nearHandFrac;
    s_hasCellStats = true;
    bool handSeen = occludedCells > 0 || nearHandFrac > NEAR_HAND_FRAC;

    // 5. 検出結果オーバーレイ描画
    if (outDebugPixels != nullptr) {
        // 黄色ポリライン (太さ 4 で AR でもクッキリ表示)
        std::vector<std::vector<cv::Point>> polys = { bestQuad };
        // 手がかかっているフレームは橙の枠 (この盤面は判定に使わない)
        cv::Scalar frameColor = handSeen ? cv::Scalar(255, 140, 0, 255) : cv::Scalar(255, 255, 0, 255);
        cv::polylines(debugImg, polys, true, frameColor, 4);

        // 検出した石を描画 (白石/黒石 + 視認性の高いネオングリーン輪郭)
        cv::Mat invM = boardM.inv();
        for (int y = 0; y < 8; ++y) {
            for (int x = 0; x < 8; ++x) {
                int disc = outBoard[y * 8 + x];
                if (disc == 0) continue;

                std::vector<cv::Point2f> centerPt = {
                    cv::Point2f(x * cellSize + cellSize * 0.5f, y * cellSize + cellSize * 0.5f)
                };
                std::vector<cv::Point2f> camPt;
                cv::perspectiveTransform(centerPt, camPt, invM);

                cv::Point center(static_cast<int>(camPt[0].x), static_cast<int>(camPt[0].y));
                cv::Scalar color = (disc == 1) ? cv::Scalar(20, 20, 20, 255) : cv::Scalar(250, 250, 250, 255);
                cv::circle(debugImg, center, 12, color, -1);
                cv::circle(debugImg, center, 12, cv::Scalar(0, 255, 100, 255), 2);
            }
        }

        std::memcpy(outDebugPixels, debugImg.data, procW * procH * 4);
    }

    return 1;
}

} // anonymous namespace

extern "C" {

/**
 * @brief オセロ盤面の認識と石の判定を一括で実行する C++ ネイティブ関数 (RGBA/BGRA入力)
 */
EXPORT_API int OthelloCv_RecognizeBoard(
    const unsigned char* srcPixels,
    int width,
    int height,
    int isBgra,
    int* outBoard,
    float* outCorners,
    unsigned char* outDebugPixels,
    int warpSize,
    int minAreaThreshold,
    int blackThreshold,
    int whiteThreshold,
    int transparentBg
) {
    if (!srcPixels || width <= 0 || height <= 0 || !outBoard || !outCorners) {
        return 0;
    }

    cv::Mat src(height, width, CV_8UC4, const_cast<unsigned char*>(srcPixels));
    cv::Mat bgr;
    if (isBgra) {
        cv::cvtColor(src, bgr, cv::COLOR_BGRA2BGR);
    } else {
        cv::cvtColor(src, bgr, cv::COLOR_RGBA2BGR);
    }

    return ProcessBgrImage(
        bgr, width, height,
        outBoard, outCorners, outDebugPixels,
        warpSize, minAreaThreshold, blackThreshold, whiteThreshold,
        transparentBg
    );
}

/**
 * @brief XREAL カメラの YUV420 プレーンを直接受け取り、OpenCV で認識および描画を行う
 */
EXPORT_API int OthelloCv_RecognizeBoardYUV(
    const unsigned char* yPlane,
    const unsigned char* uPlane,
    const unsigned char* vPlane,
    int width,
    int height,
    int* outBoard,
    float* outCorners,
    unsigned char* outDebugPixels,
    int outWidth,
    int outHeight,
    int warpSize,
    int minAreaThreshold,
    int blackThreshold,
    int whiteThreshold,
    int transparentBg
) {
    if (outWidth <= 0) outWidth = 640;
    if (outHeight <= 0) outHeight = 360;

    // 防御策: パラメータ不正時でも決して黒画面にせず、診断用ストライプを描画
    if (!yPlane || !uPlane || !vPlane || width <= 0 || height <= 0 || !outBoard || !outCorners) {
        if (outDebugPixels != nullptr) {
            for (int y = 0; y < outHeight; ++y) {
                for (int x = 0; x < outWidth; ++x) {
                    int idx = (y * outWidth + x) * 4;
                    bool stripe = ((x + y) / 16) % 2 == 0;
                    outDebugPixels[idx + 0] = stripe ? 0 : 20;    // R
                    outDebugPixels[idx + 1] = stripe ? 180 : 40;  // G
                    outDebugPixels[idx + 2] = stripe ? 220 : 90;  // B
                    outDebugPixels[idx + 3] = 255;                // A (100% Opaque)
                }
            }
        }
        return 0;
    }

    width = width & ~1;
    height = height & ~1;

    // I420 (YUV420p) バッファの組み立て
    int ySize = width * height;
    int uvWidth = width / 2;
    int uvHeight = height / 2;
    int uvSize = uvWidth * uvHeight;
    cv::Mat i420(height + uvHeight, width, CV_8UC1);

    std::memcpy(i420.data, yPlane, ySize);
    std::memcpy(i420.data + ySize, uPlane, uvSize);
    std::memcpy(i420.data + ySize + uvSize, vPlane, uvSize);

    cv::Mat bgrFull;
    cv::cvtColor(i420, bgrFull, cv::COLOR_YUV2BGR_I420);

    // 処理解像度 (outWidth x outHeight) へのリサイズ
    cv::Mat bgr;
    if (width != outWidth || height != outHeight) {
        cv::resize(bgrFull, bgr, cv::Size(outWidth, outHeight));
    } else {
        bgr = bgrFull;
    }

    int res = ProcessBgrImage(
        bgr, outWidth, outHeight,
        outBoard, outCorners, outDebugPixels,
        warpSize, minAreaThreshold, blackThreshold, whiteThreshold,
        transparentBg
    );

    // デバッグピクセルが有効かつ通常モードなら左上に OpenCV 稼働インジケータードット (緑) を付加
    if (outDebugPixels != nullptr && !transparentBg) {
        for (int dy = 4; dy < 14 && dy < outHeight; ++dy) {
            for (int dx = 4; dx < 14 && dx < outWidth; ++dx) {
                int p = (dy * outWidth + dx) * 4;
                outDebugPixels[p + 0] = 0;   // R
                outDebugPixels[p + 1] = 255; // G
                outDebugPixels[p + 2] = 100; // B
                outDebugPixels[p + 3] = 255; // A
            }
        }
    }

    return res;
}

/**
 * @brief 4点の対応関係から SolvePnP (3次元姿勢推定) を実行する
 * @param objPts 3Dローカル座標 (4点 x 3 = 12 floats: X, Y, Z)
 * @param imgPts 2D画像座標 (4点 x 2 = 8 floats: u, v)
 * @param fx カメラ焦点距離 X
 * @param fy カメラ焦点距離 Y
 * @param cx カメラ主点 X
 * @param cy カメラ主点 Y
 * @param outRvec 出力回転ベクトル (3 floats: Rodrigues形式)
 * @param outTvec 出力並進ベクトル (3 floats: tx, ty, tz)
 * @return 1: 成功, 0: 失敗
 */
EXPORT_API int OthelloCv_SolvePnP(
    const float* objPts,
    const float* imgPts,
    float fx, float fy, float cx, float cy,
    float* outRvec,
    float* outTvec
) {
    if (!objPts || !imgPts || !outRvec || !outTvec) return 0;

    std::vector<cv::Point3f> objectPoints(4);
    for (int i = 0; i < 4; ++i) {
        objectPoints[i] = cv::Point3f(objPts[i * 3 + 0], objPts[i * 3 + 1], objPts[i * 3 + 2]);
    }

    std::vector<cv::Point2f> imagePoints(4);
    for (int i = 0; i < 4; ++i) {
        imagePoints[i] = cv::Point2f(imgPts[i * 2 + 0], imgPts[i * 2 + 1]);
    }

    cv::Mat cameraMatrix = (cv::Mat_<double>(3, 3) <<
        fx, 0.0, cx,
        0.0, fy, cy,
        0.0, 0.0, 1.0
    );
    cv::Mat distCoeffs = cv::Mat::zeros(4, 1, CV_64F);

    cv::Mat rvec, tvec;
    // 平面正方形に最適な IPPE_SQUARE を優先
    bool success = cv::solvePnP(objectPoints, imagePoints, cameraMatrix, distCoeffs, rvec, tvec, false, cv::SOLVEPNP_IPPE_SQUARE);
    if (!success) {
        success = cv::solvePnP(objectPoints, imagePoints, cameraMatrix, distCoeffs, rvec, tvec, false, cv::SOLVEPNP_ITERATIVE);
    }

    if (success) {
        outRvec[0] = static_cast<float>(rvec.at<double>(0));
        outRvec[1] = static_cast<float>(rvec.at<double>(1));
        outRvec[2] = static_cast<float>(rvec.at<double>(2));

        outTvec[0] = static_cast<float>(tvec.at<double>(0));
        outTvec[1] = static_cast<float>(tvec.at<double>(1));
        outTvec[2] = static_cast<float>(tvec.at<double>(2));
        return 1;
    }
    return 0;
}

/**
 * @brief 直近の認識フレームにおける 64マスの HSV 統計量を取得 (動的キャリブレーション用)
 * @param outValues 64要素の明度/輝度配列 (0..255)
 * @param outSaturations 64要素の彩度配列 (0..255, 任意)
 * @param outHues 64要素の色相配列 (0..180, 任意)
 * @return 1: 取得成功, 0: データ未取得
 */
EXPORT_API int OthelloCv_GetLastCellStats(
    float* outValues,
    float* outSaturations,
    float* outHues
) {
    if (!s_hasCellStats || !outValues) return 0;
    std::memcpy(outValues, s_lastCellValues, sizeof(float) * 64);
    if (outSaturations) {
        std::memcpy(outSaturations, s_lastCellSaturations, sizeof(float) * 64);
    }
    if (outHues) {
        std::memcpy(outHues, s_lastCellHues, sizeof(float) * 64);
    }
    return 1;
}

/**
 * @brief 直近フレームの石の判定に使った基準を取得する (画面表示・調査用)
 * @param outInfo 8 要素: [0] 盤の緑の割合の基準, [1] 緑とみなす下限, [2] 空きマスの明るさ,
 *                [3] 手がかかっていたマスの数 (1 以上なら、そのフレームの盤面は使わない),
 *                [4] 盤の内側と外周の余白にある手の画素の割合 (0.001 を超えたら、そのフレームの盤面は使わない),
 *                [5] [6] 線に合わせたマス目の、緑の輪郭からのずれ (行・列、マス単位),
 *                [7] 1 = 線に合わせられた, 0 = 線が見えず緑の輪郭のまま
 * @param outGreen 64 要素の各マス上半分の緑の割合 (任意)
 * @return 1: 取得成功, 0: データ未取得
 */
EXPORT_API int OthelloCv_GetLastJudgeInfo(
    float* outInfo,
    float* outGreen
) {
    if (!s_hasCellStats || !outInfo) return 0;
    outInfo[0] = s_lastFeltGreen;
    outInfo[1] = s_lastGreenCut;
    outInfo[2] = s_lastFeltBright;
    outInfo[3] = static_cast<float>(s_lastOccludedCells);
    outInfo[4] = s_lastNearHandFrac;
    outInfo[5] = s_lastGridRowShift;
    outInfo[6] = s_lastGridColShift;
    outInfo[7] = static_cast<float>(s_lastGridFitted);
    if (outGreen) {
        std::memcpy(outGreen, s_lastCellGreen, sizeof(float) * 64);
    }
    return 1;
}

/**
 * @brief 手を探す範囲の、盤の外への余白を設定する (盤の平面でのマス数。0〜2 に収める)
 */
EXPORT_API void OthelloCv_SetHandCheckMargin(float cells) {
    if (!(cells >= 0.0f)) cells = 0.0f; // NaN も 0 にする
    s_handMarginCells = std::min(cells, 2.0f);
}

} // extern "C"
