sealed class LinearDemandModel(double[] weights)
{
    static double[] Features(int[] history)
    {
        var recent = history[^7..].Average();
        var earlier = history[..7].Average();
        return [1, recent / 20, (recent - earlier) / 4];
    }

    static double Score(double[] coefficients, double[] features) =>
        coefficients.Zip(features, (coefficient, value) => coefficient * value).Sum();

    public double Predict(int[] history)
    {
        if (history.All(value => value == 0)) return 0;
        return Math.Clamp(20 * Score(weights, Features(history)), 0, 2.0 * history.Max());
    }

    public static LinearDemandModel Train(SalesExample[]? sharedExamples = null)
    {
        var random = new Random(42);
        var examples = sharedExamples ?? Enumerable.Range(0, 1200).Select(_ =>
        {
            var level = 2 + 18 * random.NextDouble();
            var trend = -0.25 + 0.6 * random.NextDouble();
            var series = Enumerable.Range(0, 28).Select(day =>
            {
                var noise = 1.8 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()))
                    * Math.Cos(2 * Math.PI * random.NextDouble());
                return Math.Max(0, (int)Math.Round(level + day * trend + noise));
            }).ToArray();
            return new SalesExample(series[..14], series[14..].Average());
        }).ToArray();
        var training = examples.Select(example =>
            (Values: Features(example.History), Target: example.Target / 20)).ToArray();
        var weights = new double[3];
        for (var epoch = 0; epoch < 700; epoch++)
        {
            var gradient = new double[weights.Length];
            foreach (var (values, target) in training)
            {
                var error = Score(weights, values) - target;
                for (var i = 0; i < gradient.Length; i++) gradient[i] += error * values[i];
            }
            for (var i = 0; i < weights.Length; i++) weights[i] -= 0.16 * gradient[i] / training.Length;
        }

        return new LinearDemandModel(weights);
    }
}
