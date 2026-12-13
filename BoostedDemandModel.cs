sealed class BoostedDemandModel(double initial, BoostedDemandModel.Tree[] trees)
{
    private const double LearningRate = 0.08;

    private static double[] Features(int[] history)
    {
        var earlier = history[..7].Average();
        var recent = history[^7..].Average();
        var sorted = history.Order().ToArray();
        return [recent, earlier, recent - earlier, (sorted[6] + sorted[7]) / 2.0,
            history[^3..].Average(), history.Count(value => value == 0), sorted[^1]];
    }

    public double Predict(int[] history)
    {
        if (history.All(value => value == 0)) return 0;
        var features = Features(history);
        return Math.Max(0, initial + LearningRate * trees.Sum(tree => tree.Predict(features)));
    }

    public static BoostedDemandModel Train(SalesExample[] examples)
    {
        var features = examples.Select(example => Features(example.History)).ToArray();
        var initial = examples.Average(example => example.Target);
        var estimates = Enumerable.Repeat(initial, examples.Length).ToArray();
        var indices = Enumerable.Range(0, examples.Length).ToArray();
        var trees = new Tree[90];
        for (var iteration = 0; iteration < trees.Length; iteration++)
        {
            var residuals = indices.Select(i => examples[i].Target - estimates[i]).ToArray();
            var tree = FitTree(features, residuals, indices, depth: 3);
            trees[iteration] = tree;
            foreach (var i in indices) estimates[i] += LearningRate * tree.Predict(features[i]);
        }
        return new BoostedDemandModel(initial, trees);
    }

    private static Tree FitTree(double[][] features, double[] residuals, int[] indices, int depth)
    {
        const int minLeaf = 24;
        var total = indices.Sum(i => residuals[i]);
        var mean = total / indices.Length;
        if (depth == 0 || indices.Length < 2 * minLeaf) return new Tree(mean);

        var bestGain = 1e-8;
        var bestFeature = -1;
        double threshold = 0;
        for (var feature = 0; feature < features[0].Length; feature++)
        {
            var sorted = indices.OrderBy(i => features[i][feature]).ToArray();
            double left = 0;
            for (var count = 1; count <= sorted.Length - minLeaf; count++)
            {
                left += residuals[sorted[count - 1]];
                var value = features[sorted[count - 1]][feature];
                if (count < minLeaf || value == features[sorted[count]][feature]) continue;
                var right = total - left;
                var gain = left * left / count + right * right / (sorted.Length - count) - total * mean;
                if (gain <= bestGain) continue;
                bestGain = gain;
                bestFeature = feature;
                threshold = value;
            }
        }
        if (bestFeature < 0) return new Tree(mean);
        var leftIds = indices.Where(i => features[i][bestFeature] <= threshold).ToArray();
        var rightIds = indices.Where(i => features[i][bestFeature] > threshold).ToArray();
        return new Tree(mean, bestFeature, threshold,
            FitTree(features, residuals, leftIds, depth - 1),
            FitTree(features, residuals, rightIds, depth - 1));
    }

    internal sealed record Tree(double Mean, int Feature = -1, double Threshold = 0,
        Tree? Left = null, Tree? Right = null)
    {
        public double Predict(double[] features) => Feature < 0 ? Mean
            : (features[Feature] <= Threshold ? Left! : Right!).Predict(features);
    }
}
