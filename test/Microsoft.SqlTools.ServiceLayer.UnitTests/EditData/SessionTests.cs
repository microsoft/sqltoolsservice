//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SqlTools.ServiceLayer.Connection;
using Microsoft.SqlTools.ServiceLayer.EditData;
using Microsoft.SqlTools.ServiceLayer.EditData.Contracts;
using Microsoft.SqlTools.ServiceLayer.EditData.UpdateManagement;
using Microsoft.SqlTools.ServiceLayer.QueryExecution;
using Microsoft.SqlTools.ServiceLayer.QueryExecution.Contracts;
using Microsoft.SqlTools.ServiceLayer.SqlContext;
using Microsoft.SqlTools.ServiceLayer.Test.Common;
using Microsoft.SqlTools.ServiceLayer.Test.Common.RequestContextMocking;
using Microsoft.SqlTools.ServiceLayer.UnitTests.Utility;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using IProtocolEndpoint = Microsoft.SqlTools.Hosting.Protocol.IProtocolEndpoint;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.EditData
{
    public partial class SessionTests
    {
        #region Construction Tests

        [Test]
        public void SessionConstructionNullMetadataFactory()
        {
            // If: I create a session object with a null metadata factory
            // Then: It should throw an exception
            Assert.Throws<ArgumentNullException>(() => new EditSession(null));
        }

        [Test]
        public void SessionConstructionValid()
        {
            // If: I create a session object with a proper arguments
            var mockFactory = new Mock<IEditMetadataFactory>();
            var s = new EditSession(mockFactory.Object);

            // Then:
            // ... The edit cache should not exist
            Assert.Null(s.EditCache);

            // ... The session shouldn't be initialized
            Assert.False(s.IsInitialized);
            Assert.Null(s.EditCache);
            Assert.Null(s.CommitTask);

            // ... The next row ID should be the default long
            Assert.AreEqual(default(long), s.NextRowId);
        }

        #endregion

        #region Validate Tests

        [Test]
        public void SessionValidateUnfinishedQuery()
        {
            // If: I create a session object with a query that hasn't finished execution
            // Then: It should throw an exception
            Query q = QueryExecution.Common.GetBasicExecutedQuery();
            q.HasExecuted = false;
            Assert.Throws<InvalidOperationException>(() => EditSession.ValidateQueryForSession(q));
        }

        [Test]
        public void SessionValidateIncorrectResultSet()
        {
            // Setup: Create a query that yields >1 result sets
            TestResultSet[] results =
            {
                QueryExecution.Common.StandardTestResultSet,
                QueryExecution.Common.StandardTestResultSet
            };

            // @TODO: Fix when the connection service is fixed
            ConnectionInfo ci = QueryExecution.Common.CreateConnectedConnectionInfo(results, false, false);
            ConnectionService.Instance.OwnerToConnectionMap[ci.OwnerUri] = ci;

            var fsf = MemoryFileSystem.GetFileStreamFactory();
            var query = new Query(Constants.StandardQuery, ci, new QueryExecutionSettings(), fsf);
            query.Execute();
            query.ExecutionTask.Wait();

            // If: I create a session object with a query that has !=1 result sets
            // Then: It should throw an exception
            Assert.Throws<InvalidOperationException>(() => EditSession.ValidateQueryForSession(query));
        }

        [Test]
        public void SessionValidateValidResultSet()
        {
            // If: I validate a query for a session with a valid query
            Query q = QueryExecution.Common.GetBasicExecutedQuery();
            ResultSet rs = EditSession.ValidateQueryForSession(q);

            // Then: I should get the only result set back
            Assert.NotNull(rs);
        }

        #endregion

        #region Create Row Tests

        [Test]
        public void CreateRowNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to create a row without initializing
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.CreateRow());
        }

        [Test]
        public async Task CreateRowAddFailure()
        {
            // NOTE: This scenario should theoretically never occur, but is tested for completeness
            // Setup:
            // ... Create a session with a proper query and metadata
            Query q = QueryExecution.Common.GetBasicExecutedQuery();
            ResultSet rs = q.Batches[0].ResultSets[0];
            EditTableMetadata etm = Common.GetCustomEditTableMetadata(rs.Columns.Cast<DbColumn>().ToArray());
            EditSession s = await Common.GetCustomSession(q, etm);

            // ... Add a mock edit to the edit cache to cause the .TryAdd to fail
            var mockEdit = new Mock<RowEditBase>().Object;
            s.EditCache[rs.RowCount] = mockEdit;

            // If: I create a row in the session
            // Then:
            // ... An exception should be thrown
            Assert.Throws<InvalidOperationException>(() => s.CreateRow());

            // ... The mock edit should still exist
            Assert.AreEqual(mockEdit, s.EditCache[rs.RowCount]);

            // ... The next row ID should not have changes
            Assert.AreEqual(rs.RowCount, s.NextRowId);
        }

        [Test]
        public async Task CreateRowSuccess()
        {
            // Setup: Create a session with a proper query and metadata
            Query q = QueryExecution.Common.GetBasicExecutedQuery();
            ResultSet rs = q.Batches[0].ResultSets[0];
            EditTableMetadata etm = Common.GetCustomEditTableMetadata(rs.Columns.Cast<DbColumn>().ToArray());
            EditSession s = await Common.GetCustomSession(q, etm);

            // If: I add a row to the session
            EditCreateRowResult result = s.CreateRow();

            // Then:
            // ... The new ID should be equal to the row count
            Assert.AreEqual(rs.RowCount, result.NewRowId);

            // ... The next row ID should have been incremented
            Assert.AreEqual(rs.RowCount + 1, s.NextRowId);

            // ... There should be a new row create object in the cache
            Assert.That(s.EditCache.Keys, Has.Member(result.NewRowId));
            Assert.That(s.EditCache[result.NewRowId], Is.InstanceOf<RowCreate>());

            // ... The default values should be returned (we will test this in depth below)
            Assert.That(result.DefaultValues, Is.Not.Empty);
        }

        [Test]
        public async Task CreateRowDefaultTest()
        {
            // Setup:
            // ... We will have 3 columns
            DbColumnWrapper[] cols =
            {
                new DbColumnWrapper(new TestDbColumn("col1")),    // No default
                new DbColumnWrapper(new TestDbColumn("col2")),    // Has default (defined below)
                new DbColumnWrapper(new TestDbColumn("filler"))   // Filler column so we can use the common code
            };

            // ... Metadata provider will return 3 columns
            EditColumnMetadata[] metas =
            {
                new EditColumnMetadata                   // No default
                {
                    DefaultValue = null,
                    EscapedName = cols[0].ColumnName
                },
                new EditColumnMetadata                   // Has default
                {
                    DefaultValue = "default",
                    EscapedName = cols[1].ColumnName
                },
                new EditColumnMetadata
                {
                    EscapedName = cols[2].ColumnName
                }
            };
            var etm = new EditTableMetadata
            {
                Columns = metas,
                EscapedMultipartName = "tbl",
                IsMemoryOptimized = false
            };
            etm.Extend(cols);

            // ... Create a result set
            var q = await Common.GetQuery(cols.Cast<DbColumn>().ToArray(), false);

            // ... Create a session from all this
            EditSession s = await Common.GetCustomSession(q, etm);

            // If: I add a row to the session, on a table that has defaults
            var result = s.CreateRow();

            // Then:
            // ... Result should not be null, new row ID should be > 0
            Assert.NotNull(result);
            Assert.True(result.NewRowId > 0);

            // ... There should be 3 default values (3 columns)
            Assert.That(result.DefaultValues, Is.Not.Empty);
            Assert.AreEqual(3, result.DefaultValues.Length);

            // ... There should be specific values for each kind of default
            Assert.Null(result.DefaultValues[0]);
            Assert.AreEqual("default", result.DefaultValues[1]);
        }

        #endregion

        [Test]
        [TestCaseSource(nameof(RowIdOutOfRangeData))]
        public async Task RowIdOutOfRange(long rowId, Func<EditSession, long, Task> testAction, bool isAsync)
        {
            // Setup: Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // If: I delete a row that is out of range for the result set
            // Then: I should get an exception
            if (isAsync)
            {
                Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await testAction(s, rowId));
            }
            else
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => testAction(s, rowId).GetAwaiter().GetResult());
            }
        }

        public static IEnumerable<object[]> RowIdOutOfRangeData
        {
            get
            {
                // Delete Row
                Func<EditSession, long, Task> delAction = (s, l) => { s.DeleteRow(l); return Task.CompletedTask; };
                yield return new object[] { -1L, delAction, false };
                yield return new object[] {(long) QueryExecution.Common.StandardRows, delAction, false};
                yield return new object[] { 100L, delAction, false };

                // Update Cell
                Func<EditSession, long, Task> upAction = (s, l) => { s.UpdateCell(l, 0, null); return Task.CompletedTask; };
                yield return new object[] { -1L, upAction, false };
                yield return new object[] {(long) QueryExecution.Common.StandardRows, upAction, false};
                yield return new object[] { 100L, upAction, false };

                // Revert Row
                Func<EditSession, long, Task> revertRowAction = (s, l) => s.RevertRow(l);
                yield return new object[] {-1L, revertRowAction, true};
                yield return new object[] {0L, revertRowAction, true};    // This is invalid b/c there isn't an edit pending for this row
                yield return new object[] {(long) QueryExecution.Common.StandardRows, revertRowAction, true};
                yield return new object[] {100L, revertRowAction, true};

                // Revert Cell
                Func<EditSession, long, Task> revertCellAction = (s, l) => { s.RevertCell(l, 0); return Task.CompletedTask; };
                yield return new object[] {-1L, revertCellAction, false};
                yield return new object[] {0L, revertCellAction, false};    // This is invalid b/c there isn't an edit pending for this row
                yield return new object[] {(long) QueryExecution.Common.StandardRows, revertCellAction, false};
                yield return new object[] {100L, revertCellAction, false};
            }
        }

        #region Initialize Tests

        [Test]
        public void InitializeAlreadyInitialized()
        {
            // Setup:
            // ... Create a session and fake that it has been initialized
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object) {IsInitialized = true};

            // If: I initialize it
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.Initialize(null, null, null, null, null));
        }

        [Test]
        public void InitializeAlreadyInitializing()
        {
            // Setup:
            // ... Create a session and fake that it is in progress of initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object) {InitializeTask = new Task(() => {})};

            // If: I initialize it
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.Initialize(null, null, null, null, null));
        }

        [Test]
        [TestCaseSource(nameof(InitializeNullParamsData))]
        public void InitializeNullParams(EditInitializeParams initParams, EditSession.Connector c,
            EditSession.QueryRunner qr, Func<Task> sh, Func<Exception, Task> fh)
        {
            // Setup:
            // ... Create a session that hasn't been initialized
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            Assert.Catch<ArgumentException>(() => s.Initialize(initParams, c, qr, sh, fh), "I initialize it with a missing parameter. It should throw an exception");
        }

        public static IEnumerable<object[]> InitializeNullParamsData
        {
            get
            {
                yield return new object[] {Common.BasicInitializeParameters, null, DoNothingQueryRunner, DoNothingSuccessHandler, DoNothingFailureHandler};
                yield return new object[] {Common.BasicInitializeParameters, DoNothingConnector, null, DoNothingSuccessHandler, DoNothingFailureHandler};
                yield return new object[] {Common.BasicInitializeParameters, DoNothingConnector, DoNothingQueryRunner, null, DoNothingFailureHandler};
                yield return new object[] {Common.BasicInitializeParameters, DoNothingConnector, DoNothingQueryRunner, DoNothingSuccessHandler, null};

                string[] nullOrWhitespace = {null, string.Empty, " \t\r\n"};

                // Tests with invalid object name or type
                foreach (string str in nullOrWhitespace)
                {
                    // Invalid object name
                    var eip1 = new EditInitializeParams
                    {
                        ObjectName = str,
                        ObjectType = "table",
                        Filters = new EditInitializeFiltering()
                    };
                    yield return new object[] {eip1, DoNothingConnector, DoNothingQueryRunner, DoNothingSuccessHandler, DoNothingFailureHandler};

                    // Invalid object type
                    var eip2 = new EditInitializeParams
                    {
                        ObjectName = "tbl",
                        ObjectType = str,
                        Filters = new EditInitializeFiltering()
                    };
                    yield return new object[] {eip2, DoNothingConnector, DoNothingQueryRunner, DoNothingSuccessHandler, DoNothingFailureHandler};
                }

                // Test with null init filters
                yield return new object[]
                {
                    new EditInitializeParams
                    {
                        ObjectName = "tbl",
                        ObjectType = "table",
                        Filters = null
                    },
                    DoNothingConnector,
                    DoNothingQueryRunner,
                    DoNothingSuccessHandler,
                    DoNothingFailureHandler
                };
            }
        }

        [Test]
        public async Task InitializeMetadataFails()
        {
            // Setup:
            // ... Create a metadata factory that throws
            var emf = new Mock<IEditMetadataFactory>();
            emf.Setup(f => f.GetObjectMetadata(It.IsAny<DbConnection>(), It.IsAny<string[]>(), It.IsAny<string>()))
                .Throws<Exception>();

            // ... Create a session that hasn't been initialized
            var s = new EditSession(emf.Object);

            // ... Create a mock for verifying the failure handler will be called
            var successHandler = DoNothingSuccessMock;
            var failureHandler = DoNothingFailureMock;

            // If: I initalize the session with a metadata factory that will fail
            s.Initialize(Common.BasicInitializeParameters, DoNothingConnector, DoNothingQueryRunner, successHandler.Object, failureHandler.Object);
            await s.InitializeTask;

            // Then:
            // ... The session should not be initialized
            Assert.False(s.IsInitialized);

            // ... The failure handler should have been called once
            failureHandler.Verify(f => f(It.IsAny<Exception>()), Times.Once);

            // ... The success handler should not have been called at all
            successHandler.Verify(f => f(), Times.Never);
        }

        [Test]
        public async Task InitializeQueryFailException()
        {
            // Setup:
            // ... Create a metadata factory that will return some generic column information
            var b = QueryExecution.Common.GetBasicExecutedBatch();
            var etm = Common.GetCustomEditTableMetadata(b.ResultSets[0].Columns.Cast<DbColumn>().ToArray());
            var emf = new Mock<IEditMetadataFactory>();
            emf.Setup(f => f.GetObjectMetadata(It.IsAny<DbConnection>(), It.IsAny<string[]>(), It.IsAny<string>()))
                .Returns(etm);

            // ... Create a session that hasn't been initialized
            var s = new EditSession(emf.Object);

            // ... Create a query runner that will fail via exception
            var qr = new Mock<EditSession.QueryRunner>();
            qr.Setup(r => r(It.IsAny<string>())).Throws(new Exception("qqq"));

            // ... Create a mock for verifying the failure handler will be called
            var successHandler = DoNothingSuccessMock;
            var failureHandler = DoNothingFailureMock;

            // If: I initialize the session with a query runner that will fail
            s.Initialize(Common.BasicInitializeParameters, DoNothingConnector, qr.Object, successHandler.Object, failureHandler.Object);
            await s.InitializeTask;

            // Then:
            // ... The session should not be initialized
            Assert.False(s.IsInitialized);

            // ... The failure handler should have been called once
            failureHandler.Verify(f => f(It.IsAny<Exception>()), Times.Once);

            // ... The success handler should not have been called at all
            successHandler.Verify(f => f(), Times.Never);
        }

        [Test]
        public async Task InitializeQueryFailReturnNull([Values(null, "It fail.")] string message)
        {
            // Setup:
            // ... Create a metadata factory that will return some generic column information
            var b = QueryExecution.Common.GetBasicExecutedBatch();
            var etm = Common.GetCustomEditTableMetadata(b.ResultSets[0].Columns.Cast<DbColumn>().ToArray());
            var emf = new Mock<IEditMetadataFactory>();
            emf.Setup(f => f.GetObjectMetadata(It.IsAny<DbConnection>(), It.IsAny<string[]>(), It.IsAny<string>()))
                .Returns(etm);

            // ... Create a session that hasn't been initialized
            var s = new EditSession(emf.Object);

            // ... Create a query runner that will fail via returning a null query
            var qr = new Mock<EditSession.QueryRunner>();
            qr.Setup(r => r(It.IsAny<string>()))
                .Returns(Task.FromResult(new EditSession.EditSessionQueryExecutionState(null, message)));

            // ... Create a mock for verifying the failure handler will be called
            var successHandler = DoNothingSuccessMock;
            var failureHandler = DoNothingFailureMock;

            // If: I initialize the session with a query runner that will fail
            s.Initialize(Common.BasicInitializeParameters, DoNothingConnector, qr.Object, successHandler.Object, failureHandler.Object);
            await s.InitializeTask;

            // Then:
            // ... The session should not be initialized
            Assert.False(s.IsInitialized);

            // ... The failure handler should have been called once
            failureHandler.Verify(f => f(It.IsAny<Exception>()), Times.Once);

            // ... The success handler should not have been called at all
            successHandler.Verify(f => f(), Times.Never);
        }

        [Test]
        public async Task InitializeSuccess()
        {
            // Setup:
            // ... Create a metadata factory that will return some generic column information
            var q = QueryExecution.Common.GetBasicExecutedQuery();
            var rs = q.Batches[0].ResultSets[0];
            var etm = Common.GetCustomEditTableMetadata(rs.Columns.Cast<DbColumn>().ToArray());
            var emf = new Mock<IEditMetadataFactory>();
            emf.Setup(f => f.GetObjectMetadata(It.IsAny<DbConnection>(), It.IsAny<string[]>(), It.IsAny<string>()))
                .Returns(etm);

            // ... Create a session that hasn't been initialized
            var s = new EditSession(emf.Object);

            // ... Create a query runner that will return a successful query
            var qr = new Mock<EditSession.QueryRunner>();
            qr.Setup(r => r(It.IsAny<string>()))
                .Returns(Task.FromResult(new EditSession.EditSessionQueryExecutionState(q)));

            // ... Create a mock for verifying the failure handler will be called
            var successHandler = DoNothingSuccessMock;
            var failureHandler = DoNothingFailureMock;

            // If: I initialize the session with a query runner that will fail
            s.Initialize(Common.BasicInitializeParameters, DoNothingConnector, qr.Object, successHandler.Object, failureHandler.Object);
            await s.InitializeTask;

            // Then:
            // ... The failure handler should not have been called
            failureHandler.Verify(f => f(It.IsAny<Exception>()), Times.Never);

            // ... The success handler should have been called
            successHandler.Verify(f => f(), Times.Once);

            // ... The session should have been initialized
            Assert.True(s.IsInitialized);
            Assert.AreEqual(rs.RowCount, s.NextRowId);
            Assert.NotNull(s.EditCache);
            Assert.That(s.EditCache, Is.Empty);
        }

        #endregion

        #region Delete Row Tests

        [Test]
        public void DeleteRowNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to delete a row without initializing
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.DeleteRow(0));
        }

        [Test]
        public async Task DeleteRowAddFailure()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a mock edit to the edit cache to cause the .TryAdd to fail
            var mockEdit = new Mock<RowEditBase>().Object;
            s.EditCache[0] = mockEdit;

            // If: I delete a row in the session
            // Then:
            // ... An exception should be thrown
            Assert.Throws<InvalidOperationException>(() => s.DeleteRow(0));

            // ... The mock edit should still exist
            Assert.AreEqual(mockEdit, s.EditCache[0]);
        }

        [Test]
        public async Task DeleteRowSuccess()
        {
            // Setup: Create a session with a proper query and metadata
            var s = await GetBasicSession();

            // If: I add a row to the session
            s.DeleteRow(0);

            Assert.That(s.EditCache.Keys, Has.Member(0));
            Assert.That(s.EditCache[0], Is.InstanceOf<RowDelete>(), "There should be a new row delete object in the cache");
        }

        [Test]
        public async Task DeleteNewRowsOutOfOrder()
        {
            // Setup: Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            long originalNextRowId = s.NextRowId;

            // Create 3 new rows
            EditCreateRowResult row1 = s.CreateRow();
            EditCreateRowResult row2 = s.CreateRow();
            EditCreateRowResult row3 = s.CreateRow();

            Assert.That(s.NextRowId, Is.EqualTo(originalNextRowId + 3), "NextRowId should be incremented by 3 after creating 3 rows");
            Assert.That(s.EditCache.Count, Is.EqualTo(3), "Should have 3 rows in edit cache");

            // Delete the first created row (not the last)
            s.DeleteRow(row1.NewRowId);

            // NextRowId should NOT be decremented - this ensures row2 and row3 IDs remain valid
            Assert.That(s.NextRowId, Is.EqualTo(originalNextRowId + 3), "NextRowId should NOT be decremented when deleting a new row");
            Assert.That(s.EditCache.Count, Is.EqualTo(2), "Should have 2 rows in edit cache after deletion");
            Assert.That(s.EditCache.ContainsKey(row1.NewRowId), Is.False, "Deleted row should not be in cache");

            // Should be able to delete the last created row without error
            // This would fail if NextRowId was decremented, because row3.NewRowId >= NextRowId
            Assert.DoesNotThrow(() => s.DeleteRow(row3.NewRowId), "Should be able to delete other new rows after deleting an earlier one");
            Assert.That(s.EditCache.Count, Is.EqualTo(1), "Should have 1 row in edit cache after second deletion");

            // Should be able to delete the remaining row
            Assert.DoesNotThrow(() => s.DeleteRow(row2.NewRowId), "Should be able to delete the remaining new row");
            Assert.That(s.EditCache.Count, Is.EqualTo(0), "Should have 0 rows in edit cache after all deletions");

            // NextRowId should still be the same (IDs are never reused)
            Assert.That(s.NextRowId, Is.EqualTo(originalNextRowId + 3), "NextRowId should remain unchanged after all deletions");
        }

        #endregion

        #region Revert Row Tests

        [Test]
        public void RevertRowNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to revert a row without initializing
            // Then: I should get an exception
            Assert.ThrowsAsync<InvalidOperationException>(async () => await s.RevertRow(0));
        }

        [Test]
        public async Task RevertRowSuccess()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a mock edit to the edit cache to cause the .TryAdd to fail
            var mockEdit = new Mock<RowEditBase>().Object;
            s.EditCache[0] = mockEdit;

            // If: I revert the row that has a pending update
            EditRow revertedRow = await s.RevertRow(0);

            Assert.That(s.EditCache.Keys, Has.No.Zero, "The edit cache should not contain a pending edit for the row");

            Assert.NotNull(revertedRow, "The reverted row should be returned");
            Assert.AreEqual(0, revertedRow.Id, "The reverted row should have the correct ID");
            Assert.AreEqual(EditRow.EditRowState.Clean, revertedRow.State, "The reverted row should be clean");
        }

        [Test]
        public async Task RevertRowAfterAdding()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            EditRow[] rows = await s.GetRows(0, 10);

            int defaultRowsLength = rows.Length;

            // ... Create a row
            EditCreateRowResult result1 = s.CreateRow();

            long result1Id = result1.NewRowId;

            long addRowNextRowId = s.NextRowId;

            rows = await s.GetRows(0, 10);

            // Check that returned result of createRow matches NextRowId index.
            Assert.That(result1Id, Is.EqualTo(addRowNextRowId - 1), "The returned row ID should be one less than the current next row ID.");

            // Check that row has been added.
            Assert.That(rows.Length, Is.EqualTo(defaultRowsLength + 1), "The number of rows should include the newly created row when CreateRow is called.");

            // If: I revert the row that has a pending CreateRow (Such as when there's a row edit failure)
            await s.RevertRow(result1Id);

            rows = await s.GetRows(0, 10);

            // Check that NextRowId is NOT decremented after revert.
            // Row IDs are monotonically increasing (like DB auto-increment) and should not be reused.
            // This ensures that other new rows with higher IDs remain valid.
            Assert.That(s.NextRowId, Is.EqualTo(addRowNextRowId), "NextRowId should NOT be decremented after reverting a CreateRow edit.");

            // Check that row has been removed.
            Assert.That(rows.Length, Is.EqualTo(defaultRowsLength), "The number of rows should not include the reverted row when RevertRow is called.");

            // ... Create another row
            EditCreateRowResult result2 = s.CreateRow();

            long result2Id = result2.NewRowId;

            rows = await s.GetRows(0, 10);

            // Check that the new row gets a NEW ID (not the reverted row's ID).
            // Row IDs should never be reused to avoid conflicts with other operations.
            Assert.That(result2Id, Is.EqualTo(addRowNextRowId), "The new row should get the next available ID, not reuse the reverted row's ID.");
            Assert.That(result2Id, Is.Not.EqualTo(result1Id), "The new row ID should be different from the reverted row's ID.");

            // Check that returned result of createRow matches NextRowId index.
            Assert.That(result2Id, Is.EqualTo(s.NextRowId - 1), "The returned row ID should be one less than the current next row ID.");

            // Check that row has been added.
            Assert.That(rows.Length, Is.EqualTo(defaultRowsLength + 1), "The number of rows should include the newly created row when CreateRow is called.");
        }

        #endregion

        #region Revert Cell Tests

        [Test]
        public void RevertCellNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to revert a cell without initializing
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.RevertCell(0, 0));
        }

        [Test]
        public async Task RevertCellRowRevert()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a edit that we will say the edit was reverted if we update a cell
            var mockEdit = new Mock<RowEditBase>();
            mockEdit.Setup(e => e.RevertCell(It.IsAny<int>()))
                .Returns(new EditRevertCellResult {IsRowDirty = false});
            s.EditCache[0] = mockEdit.Object;

            // If: I update a cell that will return an implicit revert
            s.RevertCell(0, 0);

            // Then:
            // ... Set cell should have been called on the mock update once
            mockEdit.Verify(e => e.RevertCell(0), Times.Once);

            // ... The mock update should no longer be in the edit cache
            Assert.That(s.EditCache, Is.Empty);
        }

        #endregion

        #region Update Cell Tests

        [Test]
        public void UpdateCellNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to update a cell without initializing
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.UpdateCell(0, 0, ""));
        }

        [Test]
        public async Task UpdateCellExisting()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a mock edit to the edit cache to cause the .TryAdd to fail
            var mockEdit = new Mock<RowEditBase>();
            mockEdit.Setup(e => e.SetCell(It.IsAny<int>(), It.IsAny<string>()))
                .Returns(new EditUpdateCellResult {IsRowDirty = true});
            s.EditCache[0] = mockEdit.Object;

            // If: I update a cell on a row that already has a pending edit
            s.UpdateCell(0, 0, null);

            // Then:
            // ... The mock update should still be in the cache
            // ... And it should have had set cell called on it
            Assert.That(s.EditCache.Values, Has.Member(mockEdit.Object));
        }

        [Test]
        public async Task UpdateCellNew()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // If: I update a cell on a row that does not have a pending edit
            s.UpdateCell(0, 0, "");

            // Then:
            Assert.Multiple(() =>
            {
                Assert.That(s.EditCache.Keys, Has.Member(0));
                Assert.That(s.EditCache[0], Is.InstanceOf<RowUpdate>(), "A new update row edit should have been added to the cache");
            });
        }

        [Test]
        public async Task UpdateCellRowRevert()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a edit that we will say the edit was reverted if we update a cell
            var mockEdit = new Mock<RowEditBase>();
            mockEdit.Setup(e => e.SetCell(It.IsAny<int>(), It.IsAny<string>()))
                .Returns(new EditUpdateCellResult {IsRowDirty = false});
            s.EditCache[0] = mockEdit.Object;

            // If: I update a cell that will return an implicit revert
            s.UpdateCell(0, 0, null);

            // Then:
            // ... Set cell should have been called on the mock update once
            mockEdit.Verify(e => e.SetCell(0, null), Times.Once);

            // ... The mock update should no longer be in the edit cache
            Assert.That(s.EditCache, Is.Empty);
        }



        #endregion

        #region SubSet Tests

        [Test]
        public void SubsetNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to update a cell without initializing
            // Then: I should get an exception
            Assert.ThrowsAsync<InvalidOperationException>(() => s.GetRows(0, 100));
        }

        [Test]
        public async Task GetRowsNoEdits()
        {
            // Setup: Create a session with a proper query and metadata
            Query q = QueryExecution.Common.GetBasicExecutedQuery();
            ResultSet rs = q.Batches[0].ResultSets[0];
            EditTableMetadata etm = Common.GetCustomEditTableMetadata(rs.Columns.Cast<DbColumn>().ToArray());
            EditSession s = await Common.GetCustomSession(q, etm);

            // If: I ask for 3 rows from session skipping the first
            EditRow[] rows = await s.GetRows(1, 3);

            // Then:
            // ... I should get back 3 rows
            Assert.AreEqual(3, rows.Length);

            // ... Each row should...
            for (int i = 0; i < rows.Length; i++)
            {
                EditRow er = rows[i];

                // ... Have properly set IDs
                Assert.AreEqual(i + 1, er.Id);

                // ... Have cells equal to the cells in the result set
                DbCellValue[] cachedRow = rs.GetRow(i + 1).ToArray();
                Assert.AreEqual(cachedRow.Length, er.Cells.Length);
                for (int j = 0; j < cachedRow.Length; j++)
                {
                    Assert.AreEqual(cachedRow[j].DisplayValue, er.Cells[j].DisplayValue);
                    Assert.AreEqual(cachedRow[j].IsNull, er.Cells[j].IsNull);
                    Assert.False(er.Cells[j].IsDirty);
                }

                // ... Be clean, since we didn't apply any updates
                Assert.AreEqual(EditRow.EditRowState.Clean, er.State);
                Assert.False(er.IsDirty);
            }
        }

        [Test]
        public async Task GetRowsPendingUpdate()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a cell update to it
            s.UpdateCell(1, 0, "foo");

            // If: I ask for 3 rows from the session, skipping the first, including the updated one
            EditRow[] rows = await s.GetRows(1, 3);

            // Then:
            // ... I should get back 3 rows
            Assert.AreEqual(3, rows.Length);

            // ... The first row should reflect that there is an update pending
            //     (More in depth testing is done in the RowUpdate class tests)
            var updatedRow = rows[0];
            Assert.AreEqual(EditRow.EditRowState.DirtyUpdate, updatedRow.State);
            Assert.AreEqual("foo", updatedRow.Cells[0].DisplayValue);

            // ... The other rows should be clean
            for (int i = 1; i < rows.Length; i++)
            {
                Assert.AreEqual(EditRow.EditRowState.Clean, rows[i].State);
            }
        }

        [Test]
        public async Task GetRowsPendingDeletion()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a row deletion
            s.DeleteRow(1);

            // If: I ask for 3 rows from the session, skipping the first, including the updated one
            EditRow[] rows = await s.GetRows(1, 3);

            // Then:
            // ... I should get back 3 rows
            Assert.AreEqual(3, rows.Length);

            // ... The first row should reflect that there is an update pending
            //     (More in depth testing is done in the RowUpdate class tests)
            var updatedRow = rows[0];
            Assert.AreEqual(EditRow.EditRowState.DirtyDelete, updatedRow.State);
            Assert.That(updatedRow.Cells[0].DisplayValue, Is.Not.Empty);

            // ... The other rows should be clean
            for (int i = 1; i < rows.Length; i++)
            {
                Assert.AreEqual(EditRow.EditRowState.Clean, rows[i].State);
            }
        }

        [Test]
        public async Task GetRowsPendingInsertion()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a row creation
            s.CreateRow();

            // If: I ask for the rows including the new rows
            EditRow[] rows = await s.GetRows(0, 6);

            // Then:
            // ... I should get back 6 rows
            Assert.AreEqual(6, rows.Length);

            // ... The last row should reflect that there's a new row
            var updatedRow = rows[5];
            Assert.AreEqual(EditRow.EditRowState.DirtyInsert, updatedRow.State);

            // ... The other rows should be clean
            for (int i = 0; i < rows.Length - 1; i++)
            {
                Assert.AreEqual(EditRow.EditRowState.Clean, rows[i].State);
            }
        }

        [Test]
        public async Task GetRowsAllNew()
        {
            // Setup:
            // ... Create a session with a query and metadata
            EditSession s = await GetBasicSession();

            // ... Add a few row creations
            s.CreateRow();
            s.CreateRow();
            s.CreateRow();

            // If: I ask for the rows included the new rows
            EditRow[] rows = await s.GetRows(5, 5);

            // Then:
            // ... I should get back 3 rows back
            Assert.AreEqual(3, rows.Length);

            Assert.That(rows.Select(r => r.State), Has.All.EqualTo(EditRow.EditRowState.DirtyInsert), "All the rows should be new");
        }

        #endregion

        #region Script Edits Tests

        [Test]
        public void ScriptEditsNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to script edits without initializing
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.ScriptEdits(string.Empty));
        }

        [Test]
        public async Task ScriptNullOrEmptyOutput([Values(null, "", " \t\r\n")] string outputPath)
        {
            // Setup: Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // If: I try to script the edit cache with a null or whitespace output path
            // Then: It should throw an exception
            Assert.Throws<ArgumentNullException>(() => s.ScriptEdits(outputPath));
        }

        [Test]
        public async Task ScriptProvidedOutputPath()
        {
            // Setup:
            // ... Create a session with a proper query and metadata
            EditSession s = await GetBasicSession();

            // ... Add two mock edits that will generate a script
            var edit = new Mock<RowEditBase>();
            edit.Setup(e => e.GetScript()).Returns("test");
            s.EditCache[0] = edit.Object;
            s.EditCache[1] = edit.Object;

            using (var file = new SelfCleaningTempFile())
            {
                // If: I script the edit cache to a local output path
                string outputPath = s.ScriptEdits(file.FilePath);

                // Then:
                // ... The output path used should be the same as the one we provided
                Assert.AreEqual(file.FilePath, outputPath);

                // ... The written file should have two lines, one for each edit
                Assert.AreEqual(2, File.ReadAllLines(outputPath).Length);
            }
        }

        [Test]
        public void ScriptEditsNoParamNotInitialized()
        {
            // Setup:
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // Assert:
            Assert.Throws<InvalidOperationException>(() => s.ScriptEdits());
        }

        [Test]
        public async Task ScriptEditsNoParamNoEdits()
        {
            // Setup:
            EditSession s = await GetBasicSession();

            // Action:
            string[] scripts = s.ScriptEdits();

            // Assert:
            Assert.That(scripts, Is.Empty);
        }

        [Test]
        public async Task ScriptEditsNoParamSingleEdit()
        {
            // Setup:
            EditSession s = await GetBasicSession();

            var edit = new Mock<RowEditBase>();
            edit.Setup(e => e.GetScript()).Returns("INSERT statement");
            s.EditCache[0] = edit.Object;

            // Action:
            string[] scripts = s.ScriptEdits();

            // Assert:
            Assert.That(scripts, Does.Contain("INSERT statement"));
        }

        [Test]
        public async Task ScriptEditsNoParamMultipleEdits()
        {
            // Setup:
            EditSession s = await GetBasicSession();

            var insert = new Mock<RowEditBase>();
            insert.Setup(e => e.GetScript()).Returns("INSERT statement");

            var update = new Mock<RowEditBase>();
            update.Setup(e => e.GetScript()).Returns("UPDATE statement");

            var delete = new Mock<RowEditBase>();
            delete.Setup(e => e.GetScript()).Returns("DELETE statement");

            s.EditCache[0] = insert.Object;
            s.EditCache[1] = update.Object;
            s.EditCache[2] = delete.Object;

            // Action:
            string[] scripts = s.ScriptEdits();

            // Assert:
            Assert.That(scripts, Does.Contain("INSERT statement"));
            Assert.That(scripts, Does.Contain("UPDATE statement"));
            Assert.That(scripts, Does.Contain("DELETE statement"));
        }

        #endregion

        #region Commit Tests

        [Test]
        public void CommitEditsNotInitialized()
        {
            // Setup:
            // ... Create a session without initializing
            var emf = new Mock<IEditMetadataFactory>();
            var s = new EditSession(emf.Object);

            // If: I ask to script edits without initializing
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(() => s.CommitEdits(null, null, null));
        }

        [Test]
        public async Task CommitNullConnection()
        {
            // Setup: Create a basic session
            EditSession s = await GetBasicSession();

            // If: I attempt to commit with a null connection
            // Then: I should get an exception
            Assert.Throws<ArgumentNullException>(
                () => s.CommitEdits(null, () => Task.CompletedTask, e => Task.CompletedTask));
        }

        [Test]
        public async Task CommitNullSuccessHandler()
        {
            // Setup:
            // ... Create a basic session
            EditSession s = await GetBasicSession();

            // ... Mock db connection
            DbConnection conn = new TestSqlConnection(null);

            // If: I attempt to commit with a null success handler
            // Then: I should get an exception
            Assert.Throws<ArgumentNullException>(() => s.CommitEdits(conn, null, e => Task.CompletedTask));
        }

        [Test]
        public async Task CommitNullFailureHandler()
        {
            // Setup:
            // ... Create a basic session
            EditSession s = await GetBasicSession();

            // ... Mock db connection
            DbConnection conn = new TestSqlConnection(null);

            // If: I attempt to commit with a null success handler
            // Then: I should get an exception
            Assert.Throws<ArgumentNullException>(() => s.CommitEdits(conn, () => Task.CompletedTask, null));
        }

        [Test]
        public async Task CommitInProgress()
        {
            // Setup:
            // ... Basic session and db connection
            EditSession s = await GetBasicSession();
            DbConnection conn = new TestSqlConnection(null);

            // ... Mock a task that has not completed
            var notCompleted = new Task(() => {});
            s.CommitTask = notCompleted;

            // If: I attempt to commit while a task is in progress
            // Then: I should get an exception
            Assert.Throws<InvalidOperationException>(
                () => s.CommitEdits(conn, () => Task.CompletedTask, e => Task.CompletedTask));
        }

        [Test]
        public async Task CommitRejectsMutationsUntilCancellationCompletes()
        {
            EditSession session = await GetBasicSession();
            session.UpdateCell(1, 0, "pending");
            session.StartCommit((token, _) => Task.Delay(Timeout.Infinite, token), () => Task.CompletedTask, _ => Task.CompletedTask);

            try
            {
                Assert.Throws<InvalidOperationException>(() => session.UpdateCell(1, 0, "replacement"));
                Assert.Throws<InvalidOperationException>(() => session.RevertCell(1, 0));
                Assert.ThrowsAsync<InvalidOperationException>(() => session.RevertRow(1));
                Assert.Throws<InvalidOperationException>(() => session.DeleteRow(2));
                Assert.Throws<InvalidOperationException>(() => session.CreateRow());
                Assert.That((await session.GetRows(1, 1))[0].Cells[0].DisplayValue, Is.EqualTo("pending"));
            }
            finally
            {
                session.CancelCommit();
                await session.CommitTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            session.UpdateCell(1, 0, "replacement");
            Assert.That((await session.GetRows(1, 1))[0].Cells[0].DisplayValue, Is.EqualTo("replacement"));
        }

        [Test]
        public async Task CommitSuccess()
        {
            // Setup:
            // ... Basic session and db connection
            EditSession s = await GetBasicSession();
            DbConnection conn = new TestSqlConnection(null);

            // ... Add a mock commands for fun
            var edit = new Mock<RowEditBase> { CallBase = true };
            edit.Setup(e => e.GetCommand(It.IsAny<DbConnection>())).Returns<DbConnection>(dbc => dbc.CreateCommand());
            s.EditCache[0] = edit.Object;

            // If: I commit these changes (and await completion)
            bool successCalled = false;
            bool failureCalled = false;
            s.CommitEdits(conn,
                () => {
                    successCalled = true;
                    return Task.FromResult(0);
                },
                e => {
                    failureCalled = true;
                    return Task.FromResult(0);
                });
            await s.CommitTask;

            // Then:
            // ... The task should still exist
            Assert.NotNull(s.CommitTask);

            // ... The success handler should have been called (not failure)
            Assert.True(successCalled);
            Assert.False(failureCalled);

            // ... The mock edit should have generated a command and applied changes
            edit.Verify(e => e.GetCommand(conn), Times.Once);
            edit.Verify(e => e.ApplyChanges(It.IsAny<DbDataReader>()), Times.Once);

            // ... The edit cache should be empty
            Assert.That(s.EditCache, Is.Empty);
        }

        [Test]
        public async Task CommitFailure()
        {
            // Setup:
            // ... Basic session and db connection
            EditSession s = await GetBasicSession();
            DbConnection conn = new TestSqlConnection(null);

            // ... Add a mock edit that will explode on generating a command
            var edit = new Mock<RowEditBase> { CallBase = true };
            edit.Setup(e => e.GetCommand(It.IsAny<DbConnection>())).Throws<Exception>();
            s.EditCache[0] = edit.Object;

            // If: I commit these changes (and await completion)
            bool successCalled = false;
            bool failureCalled = false;
            s.CommitEdits(conn,
                () => {
                    successCalled = true;
                    return Task.FromResult(0);
                },
                e => {
                    failureCalled = true;
                    return Task.FromResult(0);
                });
            await s.CommitTask;

            // Then:
            // ... The task should still exist
            Assert.NotNull(s.CommitTask);

            // ... The error handler should have been called (not success)
            Assert.False(successCalled);
            Assert.True(failureCalled);

            // ... The mock edit should have been asked to generate a command
            edit.Verify(e => e.GetCommand(conn), Times.Once);

            // ... The edit cache should not be empty
            Assert.That(s.EditCache, Is.Not.Empty);
        }

        [Test]
        public async Task CancelledQueryDefersStaleEditConnectionDisposalUntilCommitFinishes()
        {
            EditSession session = await GetBasicSession();
            var executing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new TaskCompletionSource<DbDataReader>(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = new Mock<DbCommand>();
            command.Protected().Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync",
                ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
                .Callback(() => executing.SetResult()).Returns(output.Task);
            var edit = new Mock<RowEditBase> { CallBase = true };
            var connection = new Mock<DbConnection>();
            connection.SetupGet(c => c.State).Returns(ConnectionState.Open);
            connection.SetupGet(c => c.Database).Returns("original");
            edit.Setup(e => e.GetCommand(connection.Object)).Returns(command.Object);
            session.EditCache[0] = edit.Object;

            var primary = new Mock<DbConnection>();
            primary.SetupGet(c => c.State).Returns(ConnectionState.Open);
            primary.SetupGet(c => c.Database).Returns("changed");
            var factory = new Mock<ISqlConnectionFactory>();
            var connections = new ConnectionService(factory.Object) { ServiceHost = Mock.Of<IProtocolEndpoint>() };
            var info = new ConnectionInfo(factory.Object, Common.OwnerUri, TestObjects.GetTestConnectionDetails());
            info.ConnectionDetails.DatabaseName = "original";
            info.AddConnection(ConnectionType.Default, primary.Object);
            info.AddConnection(ConnectionType.Edit, connection.Object);
            connections.OwnerToConnectionMap[Common.OwnerUri] = info;
            var service = new EditDataService(null, connections, null);
            service.ActiveSessions[Common.OwnerUri] = session;
            var response = new EventFlowValidator<EditCommitResult>().AddResultValidation(Assert.NotNull).Complete();
            await service.HandleCommitRequest(new EditCommitParams { OwnerUri = Common.OwnerUri }, response.Object);
            try
            {
                await executing.Task.WaitAsync(TimeSpan.FromSeconds(5));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var primarySession = await connections.GetOrOpenConnection(Common.OwnerUri, ConnectionType.Default, false, timeout.Token);
                Assert.That(primarySession, Is.SameAs(primary.Object), "The default session must be able to release locks held by its transaction.");
                await connections.UpdateDatabaseContextAfterQueryAsync(info, "changed", new CancellationToken(true))
                    .WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.False);
                Assert.That(info.ConnectionDetails.DatabaseName, Is.EqualTo("changed"));
                connection.Protected().Verify("Dispose", Times.Never(), ItExpr.IsAny<bool>());
            }
            finally
            {
                output.SetResult(new Mock<DbDataReader>().Object);
                await session.CommitTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            response.Validate();
            edit.Verify(e => e.ApplyChanges(It.IsAny<DbDataReader>()), Times.Once);
            connection.Protected().Verify("Dispose", Times.Once(), true);
            Assert.That(info.HasConnectionType(ConnectionType.Edit), Is.False);
        }

        [Test]
        public async Task CancelWhileOpeningConnectionWaitsForProviderBeforeRetry([Values] bool close, [Values] bool cached)
        {
            EditSession session = await GetBasicSession();
            var edit = new Mock<RowEditBase> { CallBase = true };
            edit.Setup(e => e.GetCommand(It.IsAny<DbConnection>())).Returns(() => new TestSqlCommand(null));
            session.EditCache[0] = edit.Object;
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connection = new Mock<DbConnection>();
            connection.Setup(c => c.OpenAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
            {
                using var registration = token.Register(() => cancelled.TrySetResult(true));
                started.SetResult(true);
                await release.Task;
                token.ThrowIfCancellationRequested();
            });
            var factory = new Mock<ISqlConnectionFactory>();
            factory.Setup(f => f.CreateSqlConnection(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SqlRetryLogicBaseProvider>()))
                .Returns(connection.Object);
            var connections = new ConnectionService(factory.Object);
            var info = new ConnectionInfo(factory.Object, Common.OwnerUri, TestObjects.GetTestConnectionDetails());
            info.AddConnection(ConnectionType.Default, new TestSqlConnection());
            if (cached)
            {
                info.AddConnection(ConnectionType.Edit, connection.Object);
            }
            connections.OwnerToConnectionMap[Common.OwnerUri] = info;
            var service = new EditDataService(null, connections, null);
            service.ActiveSessions[Common.OwnerUri] = session;
            var request = new EditCommitParams { OwnerUri = Common.OwnerUri };
            var response = new EventFlowValidator<EditCommitResult>().AddStandardErrorValidation().Complete();
            await service.HandleCommitRequest(request, response.Object);

            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (close)
                {
                    session.Close();
                }
                else
                {
                    session.CancelCommit();
                }
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(session.CommitTask.IsCompleted, Is.False);
                Assert.Throws<InvalidOperationException>(() =>
                    session.CommitEdits(connection.Object, () => Task.CompletedTask, _ => Task.CompletedTask));
            }
            finally
            {
                release.TrySetResult(true);
            }
            await session.CommitTask.WaitAsync(TimeSpan.FromSeconds(5));
            response.Validate();
            Assert.That(session.EditCache, Is.Not.Empty);
            edit.Verify(e => e.GetCommand(It.IsAny<DbConnection>()), Times.Never);
            connection.Verify(c => c.OpenAsync(It.IsAny<CancellationToken>()), Times.Once);

            if (!close)
            {
                connection.Setup(c => c.OpenAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
                var retry = new EventFlowValidator<EditCommitResult>().AddResultValidation(Assert.NotNull).Complete();
                await service.HandleCommitRequest(request, retry.Object);
                await session.CommitTask.WaitAsync(TimeSpan.FromSeconds(5));
                retry.Validate();
                edit.Verify(e => e.GetCommand(connection.Object), Times.Once);
            }
        }

        [Test]
        public async Task CommitEditsCanBeCancelledViaCancelCommit()
        {
            EditSession s = await GetBasicSession();
            DbConnection conn = new TestSqlConnection(null);
            var executionStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var edit = new Mock<RowEditBase> { CallBase = true };
            edit.Setup(e => e.GetCommand(It.IsAny<DbConnection>()))
                .Returns(() => new CancellableEditDbCommand(conn, executionStarted));
            s.EditCache[0] = edit.Object;

            bool successCalled = false;
            Exception failureException = null;
            s.CommitEdits(conn,
                () =>
                {
                    successCalled = true;
                    return Task.CompletedTask;
                },
                e =>
                {
                    failureException = e;
                    return Task.CompletedTask;
                });

            await executionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => s.RevertRow(0));
            }
            finally
            {
                s.CancelCommit();
                await s.CommitTask.WaitAsync(TimeSpan.FromSeconds(5));
            }

            Assert.That(successCalled, Is.False);
            Assert.That(failureException, Is.InstanceOf<OperationCanceledException>());
            Assert.That(failureException.Message, Is.EqualTo(SR.EditDataCommitOutcomeUnknown));
            Assert.Throws<InvalidOperationException>(() => s.CommitEdits(conn, () => Task.CompletedTask, _ => Task.CompletedTask));
            Assert.Throws<InvalidOperationException>(() => s.CreateRow());
            Assert.Throws<InvalidOperationException>(() => s.ScriptEdits());
            edit.Verify(e => e.GetCommand(conn), Times.Once);
        }

        private sealed class CancellableEditDbCommand : DbCommand
        {
            private readonly TaskCompletionSource<bool> executionStarted;

            public CancellableEditDbCommand(DbConnection connection, TaskCompletionSource<bool> executionStarted)
            {
                DbConnection = connection;
                this.executionStarted = executionStarted;
            }

            public override string CommandText { get; set; }
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection DbConnection { get; set; }
            protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
            protected override DbTransaction DbTransaction { get; set; }
            public override void Cancel() { }
            public override int ExecuteNonQuery() => throw new NotSupportedException();
            public override object ExecuteScalar() => throw new NotSupportedException();
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();

            protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
            {
                executionStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null;
            }
        }

        #endregion

        #region Construct Initialize Query Tests

        [Test]
        public void ConstructQueryWithoutLimit()
        {
            // Setup: Create a metadata provider for some basic columns
            var data = new Common.TestDbColumnsWithTableMetadata(false, false, 0, 0);

            // If: I generate a query for selecting rows without a limit
            var eif = new EditInitializeFiltering
            {
                LimitResults = null
            };
            string query = EditSession.ConstructInitializeQuery(data.TableMetadata, eif);

            // Then:
            // ... The query should look like a select statement
            Regex selectRegex = GetSelectRegex();
            var match = selectRegex.Match(query);
            Assert.True(match.Success);

            // ... There should be columns in it
            Assert.AreEqual(data.DbColumns.Length, match.Groups[1].Value.Split(',').Length);

            // ... The table name should be in it
            Assert.AreEqual(data.TableMetadata.EscapedMultipartName, match.Groups[2].Value);

            Assert.That(query, Does.Not.Contain("TOP"), "It should NOT have a TOP clause in it");
        }

        [Test]
        public void ConstructQueryNegativeLimit()
        {
            // Setup: Create a metadata provider for some basic columns
            var data = new Common.TestDbColumnsWithTableMetadata(false, false, 0, 0);

            // If: I generate a query for selecting rows with a negative limit
            // Then: An exception should be thrown
            var eif = new EditInitializeFiltering
            {
                LimitResults = -1
            };
            Assert.Throws<ArgumentOutOfRangeException>(() => EditSession.ConstructInitializeQuery(data.TableMetadata, eif));
        }

        [Test]
        public void ConstructQueryWithLimit([Values(0,10,1000)]int limit)
        {
            // Setup: Create a metadata provider for some basic columns
            var data = new Common.TestDbColumnsWithTableMetadata(false, false, 0, 0);

            // If: I generate a query for selecting rows without a limit
            var eif = new EditInitializeFiltering
            {
                LimitResults = limit
            };
            string query = EditSession.ConstructInitializeQuery(data.TableMetadata, eif);

            // Then:
            // ... The query should look like a select statement
            var selectRegex = GetSelectTopRegex();
            var match = selectRegex.Match(query);
            Assert.True(match.Success);

            // ... There should be columns in it
            Assert.AreEqual(data.DbColumns.Length, match.Groups[2].Value.Split(',').Length);

            // ... The table name should be in it
            Assert.AreEqual(data.TableMetadata.EscapedMultipartName, match.Groups[3].Value);

            // ... The top count should be equal to what we provided
            int limitFromQuery;
            Assert.True(int.TryParse(match.Groups[1].Value, out limitFromQuery));
            Assert.AreEqual(limit, limitFromQuery);
        }

        #endregion

        private static EditSession.Connector DoNothingConnector
        {
            get { return () => Task.FromResult<DbConnection>(null); }
        }

        private static EditSession.QueryRunner DoNothingQueryRunner
        {
            get { return q => Task.FromResult<EditSession.EditSessionQueryExecutionState>(null); }
        }

        private static Func<Task> DoNothingSuccessHandler
        {
            get { return () => Task.FromResult(0); }
        }

        private static Func<Exception, Task> DoNothingFailureHandler
        {
            get { return e => Task.FromResult(0); }
        }

        private static Mock<Func<Task>> DoNothingSuccessMock
        {
            get {
                var successHandler = new Mock<Func<Task>>();
                successHandler.Setup(f => f()).Returns(Task.FromResult(0));
                return successHandler;
            }
        }

        private static Mock<Func<Exception, Task>> DoNothingFailureMock
        {
            get
            {
                var failureHandler = new Mock<Func<Exception, Task>>();
                failureHandler.Setup(f => f(It.IsAny<Exception>())).Returns(Task.FromResult(0));
                return failureHandler;
            }
        }

        private static async Task<EditSession> GetBasicSession()
        {
            Query q = QueryExecution.Common.GetBasicExecutedQuery();
            ResultSet rs = q.Batches[0].ResultSets[0];
            EditTableMetadata etm = Common.GetCustomEditTableMetadata(rs.Columns.Cast<DbColumn>().ToArray());
            return await Common.GetCustomSession(q, etm);
        }

        [GeneratedRegex("SELECT (.+) FROM (.+)", RegexOptions.IgnoreCase)]
        private static partial Regex GetSelectRegex();

        [GeneratedRegex("SELECT TOP (\\d+) (.+) FROM (.+)", RegexOptions.IgnoreCase)]
        private static partial Regex GetSelectTopRegex();
    }
}
