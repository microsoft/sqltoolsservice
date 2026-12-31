//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.SqlCore.Performance;
using Microsoft.SqlTools.SqlCore.Performance.Common;
using Microsoft.SqlTools.SqlCore.Performance.ForcedPlanQueries;
using Microsoft.SqlTools.SqlCore.Performance.HighVariation;
using Microsoft.SqlTools.SqlCore.Performance.OverallResourceConsumption;
using Microsoft.SqlTools.SqlCore.Performance.PlanSummary;
using Microsoft.SqlTools.SqlCore.Performance.RegressedQueries;
using Microsoft.SqlTools.SqlCore.Performance.TopResourceConsumers;
using Moq;
using NUnit.Framework;
using static Microsoft.SqlTools.SqlCore.Performance.PlanSummary.PlanSummaryConfiguration;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.QueryStore
{
    /// <summary>
    /// Compares the Query Store report queries with baselines
    /// </summary>
    [NonParallelizable]
    public class QueryStoreQueryGeneratorTests
    {
        private static readonly DateTimeOffset WindowStart = DateTimeOffset.Parse("6/10/2023 12:34:56 PM +0:00");
        private static readonly DateTimeOffset WindowEnd = WindowStart.AddDays(7);
        private static TimeInterval Window => new TimeInterval(WindowStart, WindowEnd);

        private DateTimeKind originalDisplayTimeKind;
        private QueryStoreMetricFetcher originalMetricFetcher;

        [SetUp]
        public void Setup()
        {
            originalDisplayTimeKind = QueryStoreCommonConfiguration.DisplayTimeKind;
            originalMetricFetcher = QueryStoreQueryGenerator.MetricFetcher;

            var metricFetcher = new Mock<QueryStoreMetricFetcher>();
            metricFetcher.Setup(s => s.GetAvailableMetrics(It.IsAny<SqlConnection>()))
                .Returns(new List<Metric>()
                {
                    Metric.ClrTime,
                    Metric.CPUTime,
                    Metric.Dop,
                    Metric.Duration,
                    Metric.ExecutionCount,
                    Metric.LogicalReads,
                    Metric.LogicalWrites,
                    Metric.LogMemoryUsed,
                    Metric.MemoryConsumption,
                    Metric.PhysicalReads,
                    Metric.RowCount,
                    Metric.TempDbMemoryUsed,
                    Metric.WaitTime
                });
            QueryStoreCommonConfiguration.DisplayTimeKind = DateTimeKind.Utc;
            QueryStoreQueryGenerator.MetricFetcher = metricFetcher.Object;
        }

        [TearDown]
        public void TearDown()
        {
            QueryStoreCommonConfiguration.DisplayTimeKind = originalDisplayTimeKind;
            QueryStoreQueryGenerator.MetricFetcher = originalMetricFetcher;
        }

        [Test]
        public void TopResourceConsumers()
        {
            TopResourceConsumersConfiguration config = CreateConfiguration<TopResourceConsumersConfiguration>();
            config.TimeInterval = Window;

            AssertQuery(QueryStoreBaselines.HandleGetTopResourceConsumersSummaryReportRequest,
                QueryStoreQueryGenerator.GetTopResourceConsumersSummaryReportQuery(config, "query_id", descending: true));
            AssertQuery(QueryStoreBaselines.HandleGetTopResourceConsumersDetailedSummaryReportRequest,
                QueryStoreQueryGenerator.GetTopResourceConsumersDetailedSummaryReportQuery(config, new SqlConnection(), "query_id", descending: true));
        }

        [Test]
        public void ForcedPlanQueries()
        {
            ForcedPlanQueriesConfiguration config = CreateConfiguration<ForcedPlanQueriesConfiguration>();
            config.TimeInterval = Window;

            AssertQuery(QueryStoreBaselines.HandleGetForcedPlanQueriesReportRequest,
                QueryStoreQueryGenerator.GetForcedPlanQueriesReportQuery(config, "query_id", descending: true));
        }

        [Test]
        public void TrackedQueries()
        {
            AssertQuery(QueryStoreBaselines.HandleGetTrackedQueriesReportRequest,
                QueryStoreQueryGenerator.GetTrackedQueriesReportQuery("test search text"));
        }

        [Test]
        public void HighVariationQueries()
        {
            HighVariationConfiguration config = CreateConfiguration<HighVariationConfiguration>();
            config.TimeInterval = Window;

            AssertQuery(QueryStoreBaselines.HandleGetHighVariationQueriesSummaryReportRequest,
                QueryStoreQueryGenerator.GetHighVariationQueriesSummaryReportQuery(config, "query_id", descending: true));
            AssertQuery(QueryStoreBaselines.HandleGetHighVariationQueriesDetailedSummaryReportRequest,
                QueryStoreQueryGenerator.GetHighVariationQueriesDetailedSummaryReportQuery(config, new SqlConnection(), "query_id", descending: true));
        }

        [Test]
        public void OverallResourceConsumption()
        {
            OverallResourceConsumptionConfiguration config = CreateConfiguration<OverallResourceConsumptionConfiguration>();
            config.SpecifiedTimeInterval = Window;
            config.SelectedBucketInterval = BucketInterval.Hour;

            AssertQuery(QueryStoreBaselines.HandleGetOverallResourceConsumptionReportRequest,
                QueryStoreQueryGenerator.GetOverallResourceConsumptionReportQuery(config, new SqlConnection()));
        }

        [Test]
        public void RegressedQueries()
        {
            RegressedQueriesConfiguration config = CreateConfiguration<RegressedQueriesConfiguration>();
            config.TimeIntervalHistory = Window;
            config.TimeIntervalRecent = new TimeInterval(WindowEnd.AddHours(-1), WindowEnd);
            config.MinExecutionCount = 1;

            AssertQuery(QueryStoreBaselines.HandleGetRegressedQueriesSummaryReportRequest,
                QueryStoreQueryGenerator.GetRegressedQueriesSummaryReportQuery(config));
            AssertQuery(QueryStoreBaselines.HandleGetRegressedQueriesDetailedSummaryReportRequest,
                QueryStoreQueryGenerator.GetRegressedQueriesDetailedSummaryReportQuery(config, new SqlConnection()));
        }

        [Test]
        public void PlanSummary()
        {
            var config = new PlanSummaryConfiguration()
            {
                QueryId = 97,
                TimeInterval = Window,
                TimeIntervalMode = PlanTimeIntervalMode.SpecifiedRange,
                SelectedMetric = Metric.WaitTime,
                SelectedStatistic = Statistic.Stdev
            };

            AssertQuery(QueryStoreBaselines.HandleGetPlanSummaryChartViewRequest,
                QueryStoreQueryGenerator.GetPlanSummaryChartViewQuery(config));
            AssertQuery(QueryStoreBaselines.HandleGetPlanSummaryGridViewRequest,
                QueryStoreQueryGenerator.GetPlanSummaryGridViewQuery(config, "count_executions", descending: true));
        }

        private static T CreateConfiguration<T>() where T : QueryConfigurationBase, new() => new T()
        {
            SelectedMetric = Metric.WaitTime,
            SelectedStatistic = Statistic.Stdev,
            TopQueriesReturned = 50,
            ReturnAllQueries = true,
            MinNumberOfQueryPlans = 1
        };

        private static void AssertQuery(string expected, string actual) =>
            Assert.That(actual.ReplaceLineEndings(), Is.EqualTo(expected.ReplaceLineEndings()));
    }
}
