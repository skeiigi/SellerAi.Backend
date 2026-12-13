record ModelMetrics(double ModelMae, double BaselineMae, int TestExamples, double LinearMae,
    double BoostedMae, double RefitLinearMae, string SelectedModel, int TrainingExamples, int ValidationExamples, double SevenDayMae,
    double SevenDayCoverage, double FourteenDayCoverage);

record ForecastRange(int Estimate, int Low, int High);

sealed class DemandModel(Func<int[], double> predict, Func<int[], double> predictWeek,
    double weekError, double fortnightError, ModelMetrics metrics)
{
    public ModelMetrics Metrics { get; } = metrics;

    public double Predict(int[] history) => predict(history);

    public (ForecastRange Week, ForecastRange Fortnight) Forecast(int[] history) =>
        (Range(predictWeek(history), weekError, 7), Range(predict(history), fortnightError, 14));

    private static ForecastRange Range(double daily, double error, int days)
    {
        var rounded = Math.Round(daily, 2);
        return new ForecastRange((int)Math.Ceiling(rounded * days),
            (int)Math.Floor(Math.Max(0, Math.Min(rounded, daily - error)) * days),
            (int)Math.Ceiling(Math.Max(rounded, daily + error) * days));
    }

    public static DemandModel Train()
    {
        const int trainingCount = 3600;
        const int validationCount = 900;
        const int testCount = 1200;
        var training = Generate(trainingCount, 71);
        var validation = Generate(validationCount, 72);
        var calibration = Generate(900, 74);
        var test = Generate(testCount, 73);
        var linear = LinearDemandModel.Train();
        var refitLinear = LinearDemandModel.Train(training);
        var boosted = BoostedDemandModel.Train(training);
        var week = BoostedDemandModel.Train(training.Select(WeekExample).ToArray());
        bool useBoosting = Error(validation, boosted.Predict) < Error(validation, linear.Predict);
        Func<int[], double> baseForecast = useBoosting ? boosted.Predict : linear.Predict;
        double Selected(int[] history) => Math.Max(baseForecast(history), week.Predict(history) / 2);
        var weekTest = test.Select(WeekExample).ToArray();
        var weekMargin = Margin(calibration.Select(WeekExample).ToArray(), week.Predict);
        var fortnightMargin = Margin(calibration, Selected);
        var metrics = new ModelMetrics(
            Math.Round(Error(test, Selected), 3),
            Math.Round(Error(test, history => history[^7..].Average()), 3),
            testCount,
            Math.Round(Error(test, linear.Predict), 3),
            Math.Round(Error(test, boosted.Predict), 3),
            Math.Round(Error(test, refitLinear.Predict), 3),
            useBoosting ? "gradient-boosting" : "linear-regression",
            trainingCount, validationCount,
            Math.Round(Error(weekTest, week.Predict), 3),
            Coverage(weekTest, week.Predict, weekMargin, 7),
            Coverage(test, Selected, fortnightMargin, 14));
        return new DemandModel(Selected, week.Predict, weekMargin, fortnightMargin, metrics);
    }

    private static SalesExample WeekExample(SalesExample sample) => sample with { Target = sample.WeekTarget };

    private static double Margin(SalesExample[] calibration, Func<int[], double> predict)
    {
        var errors = calibration.Select(sample => Math.Abs(predict(sample.History) - sample.Target)).Order().ToArray();
        return errors[(int)Math.Ceiling(0.8 * (errors.Length + 1)) - 1];
    }

    private static double Coverage(SalesExample[] test, Func<int[], double> predict, double margin, int days) =>
        Math.Round(test.Average(sample =>
        {
            var forecast = Range(predict(sample.History), margin, days);
            var actual = Math.Round(sample.Target * days);
            return actual >= forecast.Low && actual <= forecast.High ? 1.0 : 0;
        }), 3);

    private static double Error(SalesExample[] examples, Func<int[], double> predict) =>
        examples.Average(example => Math.Abs(predict(example.History) - example.Target));

    private static SalesExample[] Generate(int count, int seed)
    {
        var random = new Random(seed);
        return Enumerable.Range(0, count).Select(i =>
        {
            var level = 1 + 39 * Math.Pow(random.NextDouble(), 2);
            var trend = (random.NextDouble() - 0.45) * level * 0.045;
            var phase = random.Next(7);
            var promo = random.Next(4, 12);
            var series = Enumerable.Range(0, 28).Select(day =>
            {
                var noise = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()))
                    * Math.Cos(2 * Math.PI * random.NextDouble());
                var demand = (i % 4) switch
                {
                    0 => level,
                    1 => level + trend * day,
                    2 => level * (1 + 0.55 * Math.Cos(2 * Math.PI * (day + phase) / 7)),
                    _ => level * (day >= promo && day < promo + 3 ? 2.4 : 1)
                };
                return Math.Max(0, (int)Math.Round(demand + noise * (0.7 + 0.3 * Math.Sqrt(level))));
            }).ToArray();
            return new SalesExample(series[..14], series[14..].Average(), series[14..21].Average());
        }).ToArray();
    }
}

record SalesExample(int[] History, double Target, double WeekTarget = 0);
