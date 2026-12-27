using Sledge.BspEditor.Tools.DragSelect;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Drawing;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using System.Windows.Forms;
using LogicAndTrick.Oy;
using Sledge.BspEditor.Documents;
using Sledge.BspEditor.Editing.Commands.Modification;
using Sledge.BspEditor.Modification;
using Sledge.BspEditor.Modification.Operations.Selection;
using Sledge.BspEditor.Modification.Operations.Tree;
using Sledge.BspEditor.Primitives.MapObjectData;
using Sledge.BspEditor.Primitives.MapObjects;
using Sledge.BspEditor.Primitives;
using Sledge.BspEditor.Primitives.MapData;
using Sledge.BspEditor.Rendering.Viewport;
using Sledge.BspEditor.Tools.Draggable;
using Sledge.BspEditor.Tools.Vertex.Controls;
using Sledge.BspEditor.Tools.Vertex.Selection;
using Sledge.Common;
using Sledge.Common.Logging;
using Sledge.Common.Shell.Documents;
using Sledge.Common.Threading;
using Sledge.Common.Translations;
using Sledge.DataStructures.Geometric;
using Sledge.Rendering.Cameras;
using Sledge.Rendering.Overlay;
using Sledge.Rendering.Resources;
using Sledge.Rendering.Viewports;
using Sledge.Shell;
using Sledge.Shell.Input;

namespace Sledge.BspEditor.Tools.Vertex.Tools
{
	[AutoTranslate]
	[Export(typeof(VertexSubtool))]
	public class VertexPointTool : VertexSubtool
	{
		public static readonly Capability VertexPointToolCapability = Capability.Create("VertexPointTool");

		[Import] private VertexPointControl _control;

		public enum VisiblePoints
		{
			All,
			Vertices,
			Midpoints
		}

		public override string OrderHint => "A";
		public override string GetName() => "Point manipulation";
		public override Control Control => _control;

		private readonly BoxDraggableState _boxState;

		// C toggles circle select (Blender style): wheel resizes, left adds, middle removes vertex handles
		private readonly CircleSelectMode _circle = new CircleSelectMode();
		private ConcurrentDictionary<VertexSolid, VertexList> _vertices;

		private VisiblePoints _showPoints;

		public override Capability ToolCapability => VertexPointToolCapability;

		public VertexPointTool()
		{
			_vertices = new ConcurrentDictionary<VertexSolid, VertexList>();

			States.Add(new WrapperDraggableState(GetDraggables));

			_boxState = new BoxDraggableState(this)
			{
				RenderBoxText = false,
				BoxColour = Color.Orange,
				FillColour = Color.FromArgb(64, Color.DodgerBlue),
				HiddenAxisBounds = GetSelectedObjectBounds
			};
			_boxState.DragStarted += (sender, args) =>
			{
				if (!KeyboardState.Ctrl)
				{
					DeselectAll();
				}
			};

			States.Add(_boxState);

			_showPoints = VisiblePoints.All;
		}

		protected override IEnumerable<Subscription> Subscribe()
		{
			yield return Oy.Subscribe<VertexTool>("Tool:Activated", t => CycleShowPoints());
			yield return Oy.Subscribe<string>("VertexPointTool:SetVisiblePoints", v => SetVisiblePoints(v));
			yield return Oy.Subscribe<object>("VertexPointTool:Split", _ => Split());
			yield return Oy.Subscribe<object>("VertexPointTool:Merge", _ => Merge());
			yield return Oy.Subscribe<SnapToGridRequest>("BspEditor:SnapToGrid:Request", r => SnapSelectedPointsToGrid(r));
			yield return Oy.Subscribe<object>("VertexTool:DeselectAll", _ => DeselectAll());
			yield return Oy.Subscribe("VertexTool:ScaleDialog", () => OpenScaleDialog());
			yield return Oy.Subscribe("VertexTool:Triangulate", async _ => await Triangulate());

			yield return Oy.Subscribe<RightClickMenuBuilder>("MapViewport:RightClick", b =>
			{
				b.Clear();
				b.AddCommand("BspEditor:Edit:Paste");
				b.AddCommand("BspEditor:Edit:PasteSpecial");
				b.AddSeparator();
				b.AddCommand("BspEditor:Edit:Undo");
				b.AddCommand("BspEditor:Edit:Redo");
				b.AddSeparator();
				b.AddCommand("BspEditor:VertexSplitEdge");
				b.AddCommand("BspEditor:VertexMerge");
				b.AddCommand("BspEditor:VertexDeselectAll");
				b.AddCommand("BspEditor:VertexTriangulate");
				b.AddSeparator();
			});
		}

		private void SetVisiblePoints(string visiblePoints)
		{
			if (Enum.TryParse(visiblePoints, true, out VisiblePoints p) && p != _showPoints)
			{
				_showPoints = p;
				Invalidate();
			}

			_control.SetVisiblePoints(_showPoints);
		}

		private void CycleShowPoints()
		{
			var side = (int)_showPoints;
			side = (side + 1) % (Enum.GetValues(typeof(VisiblePoints)).Length);
			_showPoints = (VisiblePoints)side;
			Invalidate();

			_control.SetVisiblePoints(_showPoints);
		}

		#region Box confirm / cancel

		private void HandleKeyDown(ViewportEvent e)
		{
			if (e.KeyCode == Keys.Enter)
			{
				Confirm();
				e.Handled = true;
			}
			else if (e.KeyCode == Keys.Escape)
			{
				Cancel();
				e.Handled = true;
			}
			else if (KeyboardState.Ctrl && (e.KeyCode == Keys.Oemplus || e.KeyCode == Keys.Add))
			{
				// Ctrl + "+" selects every vertex handle that shares a position with the current selection.
				SelectMore();
				e.Handled = true;
			}
			else if (KeyboardState.Ctrl && (e.KeyCode == Keys.OemMinus || e.KeyCode == Keys.Subtract))
			{
				// Ctrl + "-" deselects the handles that only sit at a single shared position.
				SelectLess();
				e.Handled = true;
			}
		}

		protected override void KeyDown(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (HandleCircleKey(viewport, e)) return;
			HandleKeyDown(e);
			base.KeyDown(document, viewport, camera, e);


			// Arrow keys move the vertices only when the view isn't taking them: the 2D view pans on Shift+arrow, and on plain arrows
			// when arrow-key movement is switched off, so the vertices move exactly when it doesn't (never both at once).
			var altMovement = KeyboardState.Alt && CameraNavigationViewportSettings.EnableAltArrowKeyMovement;
			var movesGeometry = altMovement || (CameraNavigationViewportSettings.EnableArrowKeyMovement && !KeyboardState.Shift);
			var nudge = movesGeometry ? GetNudgeValue(e.KeyCode) : null;
			if (nudge != null)
			{
				var translate = camera.Expand(nudge.Value);

				var selected = GetVisiblePoints().Where(x => x.IsSelected).Distinct().SelectMany(x => x.GetStandardPointList()).ToList();
				selected.ForEach(x => x.Move(translate));


				foreach (var midpoint in selected.Select(x => x.Solid).Distinct().SelectMany(x => _vertices.TryGetValue(x, out var l) ? l.Points.Where(p => p.IsMidpoint) : new List<VertexPoint>()))
				{
					var p1 = midpoint.MidpointStart.IsDragging ? midpoint.MidpointStart.DraggingPosition : midpoint.MidpointStart.Position;
					var p2 = midpoint.MidpointEnd.IsDragging ? midpoint.MidpointEnd.DraggingPosition : midpoint.MidpointEnd.Position;
					midpoint.DraggingPosition = midpoint.Position = (p1 + p2) / 2;
				}


				// Merge points if required
				if (AutomaticallyMerge()) CheckMergedVertices();
				else if (CanMerge() && ConfirmMerge()) CheckMergedVertices();

				UpdateSolids(selected.Select(x => x.Solid).Distinct().ToList());
			}
		}

		protected override void KeyDown(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (HandleCircleKey(viewport, e)) return;
			HandleKeyDown(e);
			base.KeyDown(document, viewport, camera, e);
		}

		private void SelectMore()
		{
			// "Select more" (Ctrl+"+"): every vertex handle that sits at one of the currently selected
			// vertex positions becomes selected too. Handles are already grouped by position within a
			// solid, so this picks up the same position wherever it appears across the selected solids.
			var selectedPositions = GetVisiblePoints()
				.Where(x => x.IsSelected && !x.IsMidpoint)
				.Select(x => x.Position.Round(2))
				.ToHashSet();
			if (selectedPositions.Count == 0) return;

			foreach (var point in GetVisiblePoints().Where(x => !x.IsMidpoint))
			{
				if (selectedPositions.Contains(point.Position.Round(2)))
				{
					point.IsSelected = true;
				}
			}

			UpdateSplitEnabled();
			Invalidate();
		}

		private void SelectLess()
		{
			// "Select less" (Ctrl+"-"): drop the handles that sit at a position shared by only a single
			// currently-selected handle. Repeated presses peel off one shared layer at a time, which is
			// the exact inverse of "select more" (which groups handles by shared position).
			var selectedPoints = GetVisiblePoints().Where(x => x.IsSelected && !x.IsMidpoint).ToList();
			if (selectedPoints.Count == 0) return;

			// Count how many selected handles share each position. Positions are rounded the same way
			// the handle lists are built so equivalent vertices fall into the same bucket.
			var positionCounts = new Dictionary<Vector3, int>();
			foreach (var p in selectedPoints)
			{
				var key = p.Position.Round(2);
				positionCounts.TryGetValue(key, out var count);
				positionCounts[key] = count + 1;
			}

			// A position occupied by a single handle is the outermost layer - deselect it.
			foreach (var p in selectedPoints)
			{
				if (positionCounts[p.Position.Round(2)] <= 1) p.IsSelected = false;
			}

			UpdateSplitEnabled();
			Invalidate();
		}

		private void Confirm()
		{
			if (_boxState.State.Action != BoxAction.Drawn) return;
			var bbox = _boxState.State.GetSelectionBox();
			if (bbox != null && !bbox.IsEmpty())
			{
				SelectPointsInBox(bbox, KeyboardState.Ctrl);
				_boxState.RememberedDimensions = bbox;
			}
			_boxState.State.Action = BoxAction.Idle;

			Invalidate();
		}

		private void Cancel()
		{
			if (_boxState.State.Action != BoxAction.Idle)
			{
				_boxState.RememberedDimensions = new Box(_boxState.State.Start, _boxState.State.End);
				_boxState.State.Action = BoxAction.Idle;
			}
			else
			{
				DeselectAll();
			}

			Invalidate();
		}

		#endregion

		public override async Task SelectionChanged()
		{
			UpdateSplitEnabled();
			await UpdateVertices();
		}

		public IEnumerable<IDraggable> GetDraggables()
		{
			return GetVisiblePoints().OrderBy(x => x is not null ? x.IsSelected ? 1 : 0 : 0);
		}

		public override async Task ToolSelected()
		{
			_circle.Exit();
			await UpdateVertices();
			await base.ToolSelected();

			_control.SetVisiblePoints(_showPoints);
		}

		public override Task PreToolDeselect()
		{
			// Tidies up the solids that were edited (faces left on the same plane, vertices that no longer meet cleanly).
			// Solids that weren't edited are left exactly as they are: rebuilding their faces from their planes only adds
			// rounding error, and puts every selected solid through a full replace of its faces (slow, and it can leave them invalid).
			List<VertexSolid> objects = new List<VertexSolid>(_vertices.Keys.Where(x => x.IsDirty));
			foreach (var solid in objects)
			{
				var currentSolid = solid.Copy;
				var poly = PlanePolyhedron.Build(currentSolid.Faces.Select(x => x.Plane));
				List<MutableFace> facesToRemove = new List<MutableFace>();

				var groupedFaces = currentSolid.Faces.GroupBy(x => x.Plane);

				foreach (var faces in groupedFaces)
				{
					var face = faces.First();

					var pg = poly.Polygons.FirstOrDefault(x => x.Plane.EquivalentTo(face.Plane, 0.0075f)); // Magic number that seems to match VHE

					// No matching polygon: leave these faces alone rather than guess
					if (pg == null) continue;
					if (pg.Vertices.Any(v => float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z) || float.IsInfinity(v.X) || float.IsInfinity(v.Y) || float.IsInfinity(v.Z))) continue;

					if (faces.Count() == 1)
					{
						face.Vertices.Clear();

						foreach (var vertx in pg.Vertices)
							face.Vertices.Add(new MutableVertex(vertx));
					}
					else
					{
						facesToRemove.AddRange(faces.Where(f => f != face));

						face.Vertices.Clear();

						foreach (var vertx in pg.Vertices)
							face.Vertices.Add(new MutableVertex(vertx));
					}
				}
				foreach (var face in facesToRemove)
					currentSolid.Faces.Remove(face);
				UpdateSolids(new List<VertexSolid> { solid });
			}
			return Task.CompletedTask;
		}

		public override async Task ToolDeselected()
		{
			_circle.Exit();
			_vertices.Clear();
			await base.ToolDeselected();
		}

		public override void Update()
		{
			foreach (var v in _vertices.Values.ToList())
			{
				v.Update();
			}
		}

		private void UpdateSolids(List<VertexSolid> solids)
		{
			if (!solids.Any()) return;

			foreach (var solid in solids)
			{
				solid.IsDirty = true;
			}

			foreach (var vl in _vertices.Values.ToList()) vl.Update();
			Invalidate();
		}

		private Task UpdateVertices()
		{
			var existing = new Dictionary<VertexSolid, VertexList>(_vertices);

			var newVerts = new ConcurrentDictionary<VertexSolid, VertexList>();
			foreach (var solid in Selection)
			{
				if (existing.ContainsKey(solid))
				{
					existing[solid].Update();
					newVerts.TryAdd(solid, existing[solid]);
				}
				else
				{
					newVerts.TryAdd(solid, new VertexList(this, solid));
				}
			}

			_vertices = newVerts;

			return Task.CompletedTask;
		}

		#region Snap to grid

		/// <summary>
		/// Snap each selected vertex to the grid. Runs instead of "snap selection to grid"
		/// while the point manipulation tool is active.
		/// </summary>
		private void SnapSelectedPointsToGrid(SnapToGridRequest request)
		{
			// Being in this tool means the command is ours, even if nothing is selected
			request.Handled = true;

			var grid = GetDocument()?.Map.Data.GetOne<GridData>()?.Grid;
			if (grid == null) return;

			var pts = GetVisiblePoints().Where(x => x.IsSelected).Distinct().SelectMany(x => x.GetStandardPointList()).Distinct().ToList();
			if (!pts.Any()) return;

			var moved = false;
			foreach (var point in pts)
			{
				var target = grid.Snap(point.Position);
				if (point.Vertices.All(v => v.Position == target)) continue;
				point.SetExact(target);
				moved = true;
			}
			if (!moved) return;

			foreach (var midpoint in pts.Select(x => x.Solid).Distinct().SelectMany(x => _vertices.TryGetValue(x, out var l) ? l.Points.Where(p => p.IsMidpoint) : new List<VertexPoint>()))
			{
				midpoint.DraggingPosition = midpoint.Position = (midpoint.MidpointStart.Position + midpoint.MidpointEnd.Position) / 2;
			}

			// Merge points if required
			if (AutomaticallyMerge()) CheckMergedVertices();
			else if (CanMerge() && ConfirmMerge()) CheckMergedVertices();

			UpdateSolids(pts.Select(x => x.Solid).Distinct().ToList());
		}

		#endregion

		#region Scale dialog (Alt+E)

		/// <summary>
		/// Opens the per-axis scale dialog for the selected points. Scales around the centre of the selection,
		/// previews live, and Cancel puts the points back where they were.
		/// </summary>
		private void OpenScaleDialog()
		{
			var selected = GetVisiblePoints().Where(x => x.IsSelected && !x.IsMidpoint).Distinct()
				.SelectMany(x => x.GetStandardPointList()).Distinct().ToList();
			if (!selected.Any()) return;

			// Scale the real vertices, not the rounded handles: a handle's Position is rounded to 2dp,
			// so scaling from it moves each vertex by a different amount.
			var originals = new Dictionary<MutableVertex, Vector3>();
			foreach (var p in selected)
				foreach (var v in p.Vertices)
					originals[v] = v.Position;
			var origin = originals.Values.Aggregate(Vector3.Zero, (a, b) => a + b) / originals.Count;
			var solids = selected.Select(x => x.Solid).Distinct().ToList();

			var confirmed = false;
			using (var dialog = new VertexScaleDialog())
			{
				dialog.FactorsChanged += (s, e) => ApplyScale(originals, origin, solids, dialog.GetFactors());
				confirmed = dialog.ShowDialog() == DialogResult.OK;
			}

			if (confirmed)
			{
				// Merge points if required
				if (AutomaticallyMerge()) CheckMergedVertices();
				else if (CanMerge() && ConfirmMerge()) CheckMergedVertices();
			}
			else
			{
				// Cancelled: put every vertex back exactly where it started
				foreach (var kv in originals) kv.Key.Set(kv.Value);
				foreach (var solid in solids) solid.IsDirty = true;
				RefreshHandles(solids);
			}

			// Refresh the point lists once, now that the dialog is closed
			UpdateSolids(solids);
		}

		private void ApplyScale(Dictionary<MutableVertex, Vector3> originals, Vector3 origin, List<VertexSolid> solids, float[] factors)
		{
			var factor = new Vector3(factors[0], factors[1], factors[2]);

			// Scale each axis by its own factor, relative to the centre of the selection.
			// Each real vertex is computed from its own original position, so every vertex gets the same transform.
			foreach (var kv in originals)
			{
				kv.Key.Set(origin + (kv.Value - origin) * factor);
			}

			// Mark dirty and redraw only. The point lists are rebuilt once, when the dialog closes.
			foreach (var solid in solids) solid.IsDirty = true;
			RefreshHandles(solids);
			Invalidate();
		}

		/// <summary>
		/// Moves each handle onto its vertices (rounded to 2dp, the same as VertexList.Update) and
		/// recomputes the midpoints of the given solids. Vertices are never changed here.
		/// </summary>
		private void RefreshHandles(IEnumerable<VertexSolid> solids)
		{
			var list = solids.ToList();
			foreach (var solid in list)
			{
				if (!_vertices.TryGetValue(solid, out var vl)) continue;
				foreach (var p in vl.Points.Where(x => !x.IsMidpoint && x.Vertices.Count > 0))
				{
					p.Position = p.DraggingPosition = p.Vertices[0].Position.Round(2);
				}
			}
			foreach (var midpoint in list.SelectMany(x => _vertices.TryGetValue(x, out var l) ? l.Points.Where(p => p.IsMidpoint) : new List<VertexPoint>()))
			{
				midpoint.DraggingPosition = midpoint.Position = (midpoint.MidpointStart.Position + midpoint.MidpointEnd.Position) / 2;
			}
		}

		#endregion

		#region Merging vertices

		private bool AutomaticallyMerge()
		{
			return _control.AutomaticallyMerge;
		}

		private void Merge()
		{
			var res = CheckMergedVertices().ToList();
			if (res.Any())
			{
				UpdateSolids(res);
			}
		}

		private bool CanMerge()
		{
			foreach (var solid in Selection)
			{
				foreach (var face in solid.Copy.Faces)
				{
					for (var i = 0; i < face.Vertices.Count; i++)
					{
						var j = (i + 1) % face.Vertices.Count;
						var v1 = face.Vertices[i];
						var v2 = face.Vertices[j];

						if (!v1.Position.EquivalentTo(v2.Position, 0.01f)) continue;
						return true;
					}
				}
			}
			return false;
		}

		private bool ConfirmMerge()
		{
			return MessageBox.Show("Merge vertices?", "Overlapping vertices detected", MessageBoxButtons.YesNo) == DialogResult.Yes;
		}

		private IEnumerable<VertexSolid> CheckMergedVertices()
		{
			var res = new HashSet<VertexSolid>();

			var mergedVertices = 0;
			var removedFaces = 0;
			foreach (var solid in Selection)
			{
				foreach (var face in solid.Copy.Faces)
				{
					// Remove adjacent duplicates
					for (var i = 0; i < face.Vertices.Count; i++)
					{
						// Loop through to the start to cater for when the first & last vertices are equal
						var j = (i + 1) % face.Vertices.Count;
						var v1 = face.Vertices[i];
						var v2 = face.Vertices[j];

						if (!v1.Position.EquivalentTo(v2.Position, 0.01f)) continue;

						// Two adjacent vertices are equivalent, remove the latter...
						face.Vertices.RemoveAt(j);
						mergedVertices++;

						// Check i again with its new neighbour
						i--;
					}
				}

				// Remove empty faces from the solid

				var invalidFaces = solid.Copy.Faces.Where(x => x.Vertices.Count < 3).ToList();
				if (invalidFaces.Any())
				{
					foreach (var f in invalidFaces) solid.Copy.Faces.Remove(f);
					removedFaces += invalidFaces.Count;
					res.Add(solid);
				}
			}

			_control.ShowMergeResult(mergedVertices, removedFaces);
			return res;
		}

		#endregion

		#region Triangulate

		private async Task Triangulate()
		{
			var document = GetDocument();
			if (document == null) return;

			// Two selected vertices pick the diagonal
			var sel = GetVisiblePoints().Where(x => x.IsSelected && !x.IsMidpoint).ToList();
			var diagonal = sel.Count == 2 && sel[0].Solid == sel[1].Solid && sel[0].Vertices.Count > 0 && sel[1].Vertices.Count > 0
				? Tuple.Create(sel[0].Vertices[0].Position, sel[1].Vertices[0].Position)
				: null;

			var edited = new List<VertexSolid>();
			var splits = new List<Tuple<Solid, List<MutableFace>, List<MutableFace>>>();
			var failed = 0;

			foreach (var solid in _vertices.Keys.ToList())
			{
				var faces = solid.Copy.Faces.ToList();
				var pieces = TriangulateSplit.Run(faces.Select(x => x.GetVertices().ToArray()).ToList(), diagonal, out var bad);
				if (bad) failed++;
				if (pieces == null) continue;

				var built = pieces.Select(piece => piece.Select(f =>
				{
					var face = new MutableFace((IEnumerable<Vector3>) f.Vertices, faces[f.Source].Texture.Clone());
					// The cut face would otherwise have its texture edge-on
					if (f.IsCut) face.Texture.AlignToNormal(face.Plane.Normal);
					return face;
				}).ToList()).ToList();

				if (built.Count == 1)
				{
					solid.Copy.Faces.Clear();
					foreach (var face in built[0]) solid.Copy.Faces.Add(face);
					edited.Add(solid);
				}
				else
				{
					splits.Add(Tuple.Create(solid.Real, built[0], built[1]));
				}
			}

			UpdateSolids(edited);

			if (splits.Any()) await ReplaceWithPieces(document, splits);

			if (failed > 0)
			{
				MessageBox.Show($"{failed} solid(s) couldn't be triangulated into valid pieces and were left unchanged.", "Triangulate");
			}
		}

		private async Task ReplaceWithPieces(MapDocument document, List<Tuple<Solid, List<MutableFace>, List<MutableFace>>> splits)
		{
			// Write back pending edits and let go of the solids before they are replaced
			await Selection.Commit(document);
			await Selection.Clear(document);
			await MapDocumentOperation.Bypass(document, new Deselect(splits.Select(x => (IMapObject) x.Item1).ToList()));

			var operation = new Transaction();
			var added = new List<IMapObject>();
			foreach (var split in splits)
			{
				var original = split.Item1;
				var parentId = original.Hierarchy.Parent.ID;
				var pieces = new[] { split.Item2, split.Item3 }.Select(faces =>
				{
					var copy = (Solid) original.Copy(document.Map.NumberGenerator);
					copy.Data.Remove(x => x is Face || x is VertexHidden);
					foreach (var face in faces) copy.Data.Add(face.ToFace(document.Map.NumberGenerator));
					copy.IsSelected = false;
					copy.DescendantsChanged();
					return (IMapObject) copy;
				}).ToList();

				operation.Add(new Detatch(parentId, original));
				operation.Add(new Attach(parentId, pieces));
				added.AddRange(pieces);
			}

			await MapDocumentOperation.Perform(document, operation);
			await MapDocumentOperation.Bypass(document, new Select(added));
		}

		#endregion

		#region Splitting faces

		private void UpdateSplitEnabled()
		{
			var canSplit = CanSplit();
			_control.InvokeLater(() => _control.SplitEnabled = canSplit);
		}

		private bool CanSplit()
		{
			return GetSplitFace(out _) != null;
		}

		private MutableFace GetSplitFace(out VertexSolid solid)
		{
			solid = null;
			var selected = GetVisiblePoints().Where(x => x.IsSelected).ToList();

			Log.Debug(this.Name, $"Selected vertex count: {selected.Count}");

			// Must have two points selected
			if (selected.Count != 2) return null;

			solid = selected[0].Solid;

			// Selection must share a face
			var commonFace = selected[0].GetAdjacentFaces().Intersect(selected[1].GetAdjacentFaces()).ToList();
			if (commonFace.Count != 1) return null;

			var face = commonFace[0];
			var s = selected[0].Position;
			var e = selected[1].Position;
			var edges = face.GetEdges();

			// The points cannot be adjacent
			return edges.Any(x => (x.Start == s && x.End == e) || (x.Start == e && x.End == s))
					   ? null
					   : face;
		}
		private void Split()
		{

			var face = GetSplitFace(out var vertexSolid);
			if (face == null) return;

			var solid = vertexSolid.Copy;

			var sel = GetVisiblePoints().Where(x => x.IsSelected).ToList();
			var p1 = sel[0];
			var p2 = sel[1];






			if (p1.IsMidpoint) AddAdjacentPoint(face, p1, solid);
			if (p2.IsMidpoint) AddAdjacentPoint(face, p2, solid);

			var polygon = new Polygon(face.Vertices.Select(x => x.Position)).ToPrecisionPolygon();
			var clip = new DataStructures.Geometric.Plane(p1.Position, p2.Position, p1.Position + face.Plane.Normal * 10).ToPrecisionPlane();

			polygon.Split(clip, out var back, out var front);
			if (back == null || front == null) return;

			solid.Faces.Remove(face);
			solid.Faces.Add(new MutableFace(back.ToStandardPolygon().Vertices, face.Texture.Clone()));
			solid.Faces.Add(new MutableFace(front.ToStandardPolygon().Vertices, face.Texture.Clone()));

			UpdateSolids(new List<VertexSolid> { vertexSolid });
		}

		private void AddAdjacentPoint(MutableFace face, VertexPoint point, MutableSolid solid)
		{
			var s = point.MidpointStart.Position;
			var e = point.MidpointEnd.Position;

			foreach (var f in solid.Faces.Where(x => x != face))
			{
				var vertList = f.Vertices.ToList();

				foreach (var edge in f.GetEdges())
				{
					if (edge.Start == s && edge.End == e)
					{
						var idx = vertList.FindIndex(x => x.Position.EquivalentTo(e));
						f.Vertices.Insert(idx, new MutableVertex(point.Position));
						return;
					}
					if (edge.Start == e && edge.End == s)
					{
						var idx = vertList.FindIndex(x => x.Position.EquivalentTo(s));
						f.Vertices.Insert(idx, new MutableVertex(point.Position));
						return;
					}
				}
			}
		}

		#endregion

		#region Get point lists
		private IEnumerable<VertexPoint> GetVisiblePoints()
		{
			var points = _vertices.SelectMany(x => x.Value.Points).ToList();
			switch (_showPoints)
			{
				case VisiblePoints.All:
					return points;
				case VisiblePoints.Vertices:
					return points.Where(x => !x.IsMidpoint);
				case VisiblePoints.Midpoints:
					return points.Where(x => x.IsMidpoint);
				default:
					throw new ArgumentOutOfRangeException();
			}
		}

		private List<VertexPoint> GetPoints(OrthographicCamera camera, Vector3 position, bool allowMixed, bool topmostOnly, bool oneSolidOnly)
		{
			var p = camera.Flatten(position);
			var d = 5 / camera.Zoom; // Tolerance value = 5 pixels

			// Order by the unused Vector3 in the view (which is the up axis) descending to get the "closest" point
			var points = (from pp in GetVisiblePoints()
						  let c = camera.Flatten(pp.Position)
						  where p.X >= c.X - d && p.X <= c.X + d && p.Y >= c.Y - d && p.Y <= c.Y + d
						  let unused = camera.GetUnusedCoordinate(pp.Position)
						  orderby unused.X + unused.Y + unused.Z descending
						  select pp).ToList();

			if (!allowMixed && points.Any(x => !x.IsMidpoint)) points.RemoveAll(x => x.IsMidpoint);
			if (points.Count <= 0) return points;

			var first = points[0];
			if (topmostOnly) points = new List<VertexPoint> { first };
			if (oneSolidOnly) points.RemoveAll(x => x.Solid != first.Solid);

			return points;
		}

		#endregion

		#region Circle select

		/// <summary>C toggles circle select; Escape leaves it. Both are swallowed so nothing else reacts to them.</summary>
		private bool HandleCircleKey(MapViewport viewport, ViewportEvent e)
		{
			if (e.KeyCode == Keys.C && !KeyboardState.Ctrl && !KeyboardState.Alt && !KeyboardState.Shift)
			{
				_circle.Toggle(viewport);
				e.Handled = true;
				return true;
			}

			if (_circle.Active && e.KeyCode == Keys.Escape)
			{
				_circle.Exit();
				e.Handled = true;
				return true;
			}

			return false;
		}

		/// <summary>While circle select is on, every other mouse, drag and wheel event is swallowed here.</summary>
		private bool CircleBlocks(ViewportEvent e)
		{
			if (!_circle.Active) return false;
			e.Handled = true;
			return true;
		}

		/// <summary>Click handling: right click cancels circle select and does not open the context menu.</summary>
		private bool CircleClickBlocks(ViewportEvent e)
		{
			if (!_circle.Active) return false;
			if (e.Button == MouseButtons.Right) _circle.Exit();
			return CircleBlocks(e);
		}

		private void CircleMouseDown(MapViewport viewport, ViewportEvent e)
		{
			e.Handled = true;
			if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Middle) return;
			// One button at a time: a second button pressed while one is held does nothing
			if (!_circle.TryBegin(e.Button == MouseButtons.Left)) return;
			_circle.Move(viewport, e.X, e.Y);
			ApplyCircle(viewport, e.Button == MouseButtons.Left, true);
		}

		private void CircleMouseUp(MapViewport viewport, ViewportEvent e)
		{
			e.Handled = true;
			// Right click is handled on release: the viewport only opens the context menu on click, and that is skipped once this event is handled
			if (e.Button == MouseButtons.Right)
			{
				_circle.Exit();
				return;
			}
			if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Middle) return;
			_circle.Move(viewport, e.X, e.Y);
			var add = e.Button == MouseButtons.Left;
			if (_circle.End(add)) ApplyCircle(viewport, add, false, true);
		}

		private void CircleMouseMove(MapViewport viewport, ViewportEvent e)
		{
			e.Handled = true;
			_circle.Move(viewport, e.X, e.Y);
			_circle.ReleaseIfNotHeld();
			if (_circle.Held == CircleSelectMode.HeldButton.None) return;
			ApplyCircle(viewport, _circle.Held == CircleSelectMode.HeldButton.Add, false);
		}

		private void CircleWheel(MapViewport viewport, ViewportEvent e)
		{
			// Always swallowed while circle select is on, so the wheel never zooms (2D) or moves the camera (3D)
			e.Handled = true;
			_circle.Move(viewport, e.X, e.Y);
			_circle.Resize(e.Delta);
			if (_circle.Held != CircleSelectMode.HeldButton.None)
			{
				ApplyCircle(viewport, _circle.Held == CircleSelectMode.HeldButton.Add, false);
			}
		}

		private void ApplyCircle(MapViewport viewport, bool add, bool force, bool final = false)
		{
			if (!force && !_circle.NeedsApply(final)) return;
			var started = _circle.BeginApply();
			try
			{
				var camera = viewport.Viewport.Camera;
				var is3D = viewport.Is3D;
				var inside = GetVisiblePoints().Where(p =>
				{
					var c = camera.WorldToScreen(p.Position);
					return (!is3D || c.Z <= 1) && CircleSelectMode.ScreenPointInside(c, _circle.Center, _circle.Radius);
				}).ToList();

				// Like the box: real vertices win, midpoints are only picked when no vertex is inside
				var points = inside.Where(x => !x.IsMidpoint).ToList();
				if (!points.Any()) points = inside;

				// Only touch handles that actually change, so a stationary circle costs nothing
				points = points.Where(x => x.IsSelected != add).ToList();
				if (!points.Any()) return;

				points.ForEach(x => x.IsSelected = add);
				UpdateSplitEnabled();
				Invalidate();
			}
			finally
			{
				_circle.EndApply(started);
			}
		}

		protected override void MouseDown(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleMouseDown(viewport, e); return; }
			base.MouseDown(document, viewport, camera, e);
		}

		protected override void MouseUp(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleMouseUp(viewport, e); return; }
			base.MouseUp(document, viewport, camera, e);
		}

		protected override void MouseMove(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleMouseMove(viewport, e); return; }
			base.MouseMove(document, viewport, camera, e);
		}

		protected override void MouseWheel(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleWheel(viewport, e); return; }
			base.MouseWheel(document, viewport, camera, e);
		}

		protected override void MouseClick(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (CircleClickBlocks(e)) return;
			base.MouseClick(document, viewport, camera, e);
		}

		protected override void DragStart(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.DragStart(document, viewport, camera, e);
		}

		protected override void DragMove(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.DragMove(document, viewport, camera, e);
		}

		protected override void DragEnd(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.DragEnd(document, viewport, camera, e);
		}

		protected override void MouseUp(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleMouseUp(viewport, e); return; }
			base.MouseUp(document, viewport, camera, e);
		}

		protected override void MouseMove(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleMouseMove(viewport, e); return; }
			base.MouseMove(document, viewport, camera, e);
		}

		protected override void MouseWheel(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (_circle.Active) { CircleWheel(viewport, e); return; }
			base.MouseWheel(document, viewport, camera, e);
		}

		protected override void MouseClick(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (CircleClickBlocks(e)) return;
			base.MouseClick(document, viewport, camera, e);
		}

		protected override void MouseDoubleClick(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.MouseDoubleClick(document, viewport, camera, e);
		}

		protected override void DragStart(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.DragStart(document, viewport, camera, e);
		}

		protected override void DragMove(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.DragMove(document, viewport, camera, e);
		}

		protected override void DragEnd(MapDocument document, MapViewport viewport, PerspectiveCamera camera, ViewportEvent e)
		{
			if (CircleBlocks(e)) return;
			base.DragEnd(document, viewport, camera, e);
		}

		protected override void Render(MapDocument document, IViewport viewport, OrthographicCamera camera, Vector3 worldMin, Vector3 worldMax, I2DRenderer im)
		{
			base.Render(document, viewport, camera, worldMin, worldMax, im);
			_circle.Draw(viewport, im);
		}

		protected override void Render(MapDocument document, IViewport viewport, PerspectiveCamera camera, I2DRenderer im)
		{
			base.Render(document, viewport, camera, im);
			_circle.Draw(viewport, im);
		}

		#endregion

		#region Point selection

		protected override void MouseDown(MapDocument document, MapViewport viewport, PerspectiveCamera camera,
			ViewportEvent e)
		{
			if (_circle.Active) { CircleMouseDown(viewport, e); return; }

			var toggle = KeyboardState.Ctrl;

			var l = camera.EyeLocation;
			var pos = new Vector3((float)l.X, (float)l.Y, (float)l.Z);
			var p = new Vector3(e.X, e.Y, 0);
			const int d = 5;
			var clicked = (from point in GetVisiblePoints()
						   let c = viewport.Viewport.Camera.WorldToScreen(point.Position)
						   where c.Z <= 1
						   where p.X >= c.X - d && p.X <= c.X + d && p.Y >= c.Y - d && p.Y <= c.Y + d
						   orderby (pos - point.Position).LengthSquared()
						   select point).ToList();

			Select(clicked, toggle);
			if (clicked.Any()) e.Handled = true;
		}

		/// <summary>
		/// Bounds of every solid being edited, used so a box drawn in an ortho view covers the whole object on the hidden axis.
		/// </summary>
		private Box GetSelectedObjectBounds()
		{
			var points = Selection?.SelectMany(s => s.Copy.Faces.SelectMany(f => f.Vertices.Select(v => v.Position))).ToList();
			return points == null || !points.Any() ? null : new Box(points);
		}

		public bool SelectPointsInBox(Box box, bool toggle)
		{
			var inBox = GetVisiblePoints().Where(x => box.Vector3IsInside(x.Position) && !x.IsMidpoint).ToList();
			if (!inBox.Any()) inBox = GetVisiblePoints().Where(x => box.Vector3IsInside(x.Position)).ToList();
			Select(inBox, toggle);
			return inBox.Any();
		}

		private void Select(List<VertexPoint> points, bool toggle)
		{
			if (!points.Any()) return;
			if (!toggle) _vertices.ToList().SelectMany(x => x.Value.Points).ToList().ForEach(x => x.IsSelected = false);
			var first = points[0];
			var val = !toggle || !first.IsSelected;
			points.ForEach(x => x.IsSelected = val);

			UpdateSplitEnabled();
			Invalidate();
		}

		private void DeselectAll()
		{
			foreach (var point in _vertices.ToList().SelectMany(x => x.Value.Points))
			{
				point.IsSelected = false;
			}

			UpdateSplitEnabled();
			Invalidate();
		}

		#endregion

		#region Point clicking and dragging

		private bool _selectOnClick;

		private void PointMouseDown(OrthographicCamera camera, VertexPoint point)
		{
			if (_boxState.State.Action != BoxAction.Idle)
			{
				_boxState.RememberedDimensions = new Box(_boxState.State.Start, _boxState.State.End);
				_boxState.State.Action = BoxAction.Idle;
			}

			var vtxs = GetPoints(camera, point.Position, false, KeyboardState.Shift, true);
			if (!vtxs.Any()) return;

			_selectOnClick = true;
			if (!vtxs.Any(x => x.IsSelected))
			{
				Select(vtxs, KeyboardState.Ctrl);
				_selectOnClick = false;
			}
		}

		private void PointClick(OrthographicCamera camera, VertexPoint point)
		{
			if (!_selectOnClick) return;
			_selectOnClick = false;

			var vtxs = GetPoints(camera, point.Position, false, KeyboardState.Shift, true);
			if (!vtxs.Any()) return;
			Select(vtxs, KeyboardState.Ctrl);
		}

		private Vector3 _pointDragStart;
		private Vector3 _pointDragGridOffset;

		private void StartPointDrag(OrthographicCamera camera, ViewportEvent viewportEvent, Vector3 startLocation)
		{
			foreach (var p in GetVisiblePoints().Where(x => x.IsSelected))
			{
				p.IsDragging = true;
			}
			_pointDragStart = camera.ZeroUnusedCoordinate(startLocation);
			_pointDragGridOffset = SnapIfNeeded(camera.ZeroUnusedCoordinate(startLocation)) - camera.ZeroUnusedCoordinate(startLocation);

			Invalidate();
		}

		private void PointDrag(OrthographicCamera camera, ViewportEvent viewportEvent, Vector3 lastPosition, Vector3 position)
		{
			var delta = camera.ZeroUnusedCoordinate(position) - _pointDragStart;
			if (KeyboardState.Shift && !KeyboardState.Alt) delta -= _pointDragGridOffset;

			var selected = GetVisiblePoints().Where(x => x.IsSelected).Distinct().SelectMany(x => x.GetStandardPointList()).ToList();
			selected.ForEach(x => x.DragMove(delta));


			foreach (var midpoint in selected.Select(x => x.Solid).Distinct().SelectMany(x => _vertices.TryGetValue(x, out var l) ? l.Points.Where(p => p.IsMidpoint) : new List<VertexPoint>()))
			{
				var p1 = midpoint.MidpointStart.IsDragging ? midpoint.MidpointStart.DraggingPosition : midpoint.MidpointStart.Position;
				var p2 = midpoint.MidpointEnd.IsDragging ? midpoint.MidpointEnd.DraggingPosition : midpoint.MidpointEnd.Position;
				midpoint.DraggingPosition = midpoint.Position = (p1 + p2) / 2;
			}

			Invalidate();
		}

		private void EndPointDrag(OrthographicCamera camera, ViewportEvent viewportEvent, Vector3 endLocation)
		{
			var delta = camera.ZeroUnusedCoordinate(endLocation) - _pointDragStart;
			if (KeyboardState.Shift && !KeyboardState.Alt) delta -= _pointDragGridOffset;

			var selected = GetVisiblePoints().Where(x => x.IsSelected).ToList();
			selected.ForEach(x => x.IsDragging = false);

			// Update positions
			var pts = selected.SelectMany(x => x.GetStandardPointList()).Distinct().ToList();
			foreach (var point in pts) point.Move(delta);

			// Merge points if required
			if (AutomaticallyMerge()) CheckMergedVertices();
			else if (CanMerge() && ConfirmMerge()) CheckMergedVertices();

			UpdateSolids(pts.Select(x => x.Solid).Distinct().ToList());
		}

		#endregion
		private class VertexList
		{
			public VertexPointTool Tool { get; set; }
			public VertexSolid Solid { get; set; }
			public IList<VertexPoint> Points { get; set; }

			public VertexList(VertexPointTool tool, VertexSolid solid)
			{
				Tool = tool;
				Solid = solid;
				Points = new ThreadSafeList<VertexPoint>();
				Update();
			}

			public void Update()
			{
				var selected = Points.Where(x => x.IsSelected).ToList();
				var newPoints = new ThreadSafeList<VertexPoint>();

				var copy = Solid.Copy;

				var verts = copy.Faces.SelectMany(x => x.Vertices.Select(v => new { Location = v, Face = x })).ToList();

				// Add vertex points
				foreach (var group in verts.GroupBy(x => x.Location.Position.Round(2)))
				{
					newPoints.Add(new VertexPoint(Tool, Solid)
					{
						ID = verts.IndexOf(group.First()) + 1,
						Position = group.First().Location.Position.Round(2),
						Vertices = group.Select(x => x.Location).ToList(),
						Faces = group.Select(x => x.Face).ToList(),
						IsSelected = selected.Any(x => !x.IsMidpoint && x.Position == group.First().Location.Position.Round(2))
					});
				}

				// Add midpoints
				foreach (var group in copy.Faces.SelectMany(x => x.GetEdges()).GroupBy(x => new { Start = x.Start.Round(2), End = x.End.Round(2) }))
				{
					var s = group.Key.Start;
					var e = group.Key.End;
					var coord = (s + e) / 2;
					var mpStart = newPoints.First(x => !x.IsMidpoint && x.Position == s);
					var mpEnd = newPoints.First(x => !x.IsMidpoint && x.Position == e);
					if (!newPoints.Where(x => (x.MidpointStart == mpStart || x.MidpointStart == mpEnd) && (x.MidpointEnd == mpEnd || x.MidpointEnd == mpStart)).Any())
						newPoints.Add(new VertexPoint(Tool, Solid)
						{
							Position = coord,
							IsMidpoint = true,
							MidpointStart = mpStart,
							MidpointEnd = mpEnd,
							IsSelected = selected.Any(x => x.IsMidpoint && x.MidpointStart.Position == mpStart.Position && x.MidpointEnd.Position == mpEnd.Position)
						});
				}
				Points = newPoints;
			}
		}

		private class VertexPoint : BaseDraggable
		{
			public VertexPointTool Tool { get; set; }
			private bool _isDragging;

			public int ID { get; set; }
			public VertexSolid Solid { get; set; }
			public List<MutableVertex> Vertices { get; set; }
			public List<MutableFace> Faces { get; set; }
			public Vector3 Position { get; set; }
			public Vector3 DraggingPosition { get; set; }

			public bool IsHighlighted { get; set; }
			public bool IsSelected { get; set; }

			public bool IsDragging
			{
				get => _isDragging;
				set
				{
					if (value && !_isDragging)
					{
						_dragStart = Vertices.Select(v => v.Position).ToList();
					}
					else if (!value && _isDragging && _dragStart != null)
					{
						// Drag preview ends: put the vertices back at their exact starting positions before the final Move
						for (var i = 0; i < Vertices.Count && i < _dragStart.Count; i++) Vertices[i].Set(_dragStart[i]);
						_dragStart = null;
					}
					_isDragging = value;
					if (!IsMidpoint) return;

					MidpointStart.IsDragging = value;
					MidpointEnd.IsDragging = value;
				}
			}

			public bool IsMidpoint { get; set; }
			public VertexPoint MidpointStart { get; set; }
			public VertexPoint MidpointEnd { get; set; }

			public override Vector3 Origin => IsDragging ? DraggingPosition : Position;

			public override Vector3 ZIndex
			{
				get
				{
					var pos = IsDragging ? DraggingPosition : Position;
					if (IsSelected) pos += Vector3.One * 1000000;
					return pos;
				}
			}

			public VertexPoint(VertexPointTool tool, VertexSolid solid)
			{
				Tool = tool;
				DraggingPosition = Position = Vector3.Zero;
				Solid = solid;
				Vertices = new List<MutableVertex>();
				Faces = new List<MutableFace>();
			}

			private Color GetColor()
			{
				// Midpoints are selected = pink, deselected = yellow
				// Vertex points are selected = red, deselected = white
				var c = IsMidpoint
					? (IsSelected ? Color.DeepPink : Color.Yellow)
					: (IsSelected ? Color.Red : Color.White);
				return IsHighlighted ? c.Lighten() : c;
			}

			public IEnumerable<MutableFace> GetAdjacentFaces()
			{
				return IsMidpoint
					? MidpointStart.GetAdjacentFaces().Intersect(MidpointEnd.GetAdjacentFaces())
					: Faces;
			}

			public void Move(Vector3 delta)
			{
				Position += delta;
				if (IsMidpoint)
				{
					MidpointStart.Move(delta);
					MidpointEnd.Move(delta);
				}

				DraggingPosition = Position;
				// Offset each real vertex. Setting them to the rounded handle position would lose their exact coordinates.
				Vertices.ForEach(x => x.Set(x.Position + delta));
				Solid.IsDirty = true;
			}

			/// <summary>Puts every real vertex at exactly this position (grid snap).</summary>
			public void SetExact(Vector3 target)
			{
				Position = DraggingPosition = target.Round(2);
				Vertices.ForEach(x => x.Set(target));
				Solid.IsDirty = true;
			}

			public void DragMove(Vector3 delta)
			{
				DraggingPosition = Position + delta;
				if (IsMidpoint)
				{
					MidpointStart.DragMove(delta);
					MidpointEnd.DragMove(delta);
				}

				// Preview from the vertices' positions at the start of the drag, so repeated moves don't accumulate
				if (_dragStart != null && _dragStart.Count == Vertices.Count)
				{
					for (var i = 0; i < Vertices.Count; i++) Vertices[i].Set(_dragStart[i] + delta);
				}
			}

			private List<Vector3> _dragStart;

			private VertexPoint[] _selfArray;

			public VertexPoint[] GetStandardPointList()
			{
				return _selfArray ?? (_selfArray = IsMidpoint ? new[] { MidpointStart, MidpointEnd } : new[] { this });
			}

			public override void MouseDown(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e, Vector3 position)
			{
				e.Handled = true;
				Tool.PointMouseDown(camera, this);
			}

			public override void Click(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e, Vector3 position)
			{
				// Consume the click so the parent VertexTool doesn't also run its object selection:
				// clicking a vertex handle manipulates vertices and must not deselect the solid(s) being edited.
				e.Handled = true;
				Tool.PointClick(camera, this);
			}

			public override bool CanDrag(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e, Vector3 position)
			{
				const int width = 5;
				var screenPosition = camera.WorldToScreen(Position);
				var diff = (e.Location - screenPosition).Absolute();
				return diff.X < width && diff.Y < width;
			}

			protected virtual void SetMoveCursor(MapViewport viewport)
			{
				viewport.Control.Cursor = Cursors.SizeAll;
			}

			public override void Highlight(MapDocument document, MapViewport viewport)
			{
				IsHighlighted = true;
				SetMoveCursor(viewport);
			}

			public override void Unhighlight(MapDocument document, MapViewport viewport)
			{
				IsHighlighted = false;
				viewport.Control.Cursor = Cursors.Default;
			}

			public override void StartDrag(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e, Vector3 position)
			{
				Tool.StartPointDrag(camera, e, Position);
				base.StartDrag(document, viewport, camera, e, position);
			}

			public override void Drag(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e, Vector3 lastPosition, Vector3 position)
			{
				position = Tool.SnapIfNeeded(camera.Expand(position));
				Tool.PointDrag(camera, e, lastPosition, position);
				base.Drag(document, viewport, camera, e, lastPosition, position);
			}

			public override void EndDrag(MapDocument document, MapViewport viewport, OrthographicCamera camera, ViewportEvent e, Vector3 position)
			{
				position = Tool.SnapIfNeeded(camera.Expand(position));
				Tool.EndPointDrag(camera, e, position);
				base.EndDrag(document, viewport, camera, e, position);
			}

			public override void Render(MapDocument document, BufferBuilder builder)
			{
				// 
			}

			public override void Render(IViewport viewport, OrthographicCamera camera, Vector3 worldMin, Vector3 worldMax, I2DRenderer im)
			{
				const int size = 4;

				var opac = IsDragging ? 128 : 255;
				var spos = camera.WorldToScreen(Position);

				var color = Color.FromArgb(opac, GetColor());
				im.AddRectOutlineOpaque(new Vector2(spos.X - size, spos.Y - size), new Vector2(spos.X + size, spos.Y + size), Color.Black, color);

				if (IsDragging)
				{
					spos = camera.WorldToScreen(DraggingPosition);
					color = Color.FromArgb(128, GetColor());
					im.AddRectOutlineOpaque(new Vector2(spos.X - size, spos.Y - size), new Vector2(spos.X + size, spos.Y + size), Color.Black, color);
				}
			}

			public override void Render(IViewport viewport, PerspectiveCamera camera, I2DRenderer im)
			{
				const int size = 4;
				var p = IsDragging ? DraggingPosition : Position;

				var spos = camera.WorldToScreen(p);

				var color = Color.FromArgb(255, GetColor());

				im.AddRectOutlineOpaque(new Vector2(spos.X - size, spos.Y - size), new Vector2(spos.X + size, spos.Y + size), Color.Black, color);
			}
		}
	}
}