using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Gravity.SimulationEngine.Implementation.Computations;

internal sealed partial class BarnesHut
{
	#region Internal types

	// Highly optimized Barnes–Hut style octree (3D)
	// - Built top-down by stable in-place octant partitioning (no per-body insertion from the root)
	// - Compact 64-byte nodes, children stored contiguously, empty octants are not materialized
	// - Bodies are kept in tree (depth-first, Morton-like) order for cache-friendly traversal
	// - Mass distribution via a single reverse sweep (children always have larger indices than their parent)
	// - Iterative traversal for CalculateGravity
	public sealed class Tree
	{
		#region Internal types

		[StructLayout(LayoutKind.Sequential, Size = 64)]
		private struct Node
		{
			#region Fields

			// Center of mass and mass
			public double _comX;
			public double _comY;
			public double _comZ;
			public double _mass;

			// Cached squared width (max dimension) for traversal criterion
			public double _widthSq;

			// Radius of the body for single-body leaves, negative otherwise
			public double _bodyRadius;

			// Internal node: index of the first child node; leaf: index of the first item in _items
			public int _first;

			// Number of non-empty children (0 for leaves)
			public int _childCount;

			// Number of bodies in a leaf (> 1 only for aggregated leaves at the depth limit)
			public int _bodyCount;

			#endregion
		}

		// Reference-free (no GC write barriers when partitioning), body is looked up via _index in _bodies
		private struct Item
		{
			#region Fields

			public double _x;
			public double _y;
			public double _z;
			public int _index;

			#endregion
		}

		#endregion

		#region Fields

		private const int _chunkSize = 32; // bodies per parallel work item
		private const double _epsilonSize = 1e-12; // minimal node size to avoid endless subdivision
		private const int _maxDepth = 32; // safety bound for degenerate cases
		private const int _root = 0;

		// Internal nodes only exist up to depth _maxDepth - 1, so the traversal stack never holds more than
		// 7 pending siblings per level plus the 8 children pushed last.
		private const int _traversalStackSize = 8 * (_maxDepth + 2);

		// Thread-local stack to eliminate contention during parallel CalculateGravity calls
		[ThreadStatic] private static int[]? _threadLocalStack;

		private readonly double _maxX,
								_maxY,
								_maxZ;

		private readonly double _minX,
								_minY,
								_minZ;

		private readonly double _theta;
		private Body[] _bodies;
		private int _itemCount;
		private Item[] _items;
		private Node[] _nodes;
		private byte[] _octants;
		private Item[] _scratch;
		private long _traversalVisitCount;

		#endregion

		#region Construction

		public Tree(in Vector3D topLeft, in Vector3D bottomRight, double theta, int estimatedBodies)
		{
			_theta = theta;
			_minX = topLeft.X;
			_minY = topLeft.Y;
			_minZ = topLeft.Z;
			_maxX = bottomRight.X;
			_maxY = bottomRight.Y;
			_maxZ = bottomRight.Z;
			var bodyCapacity = Math.Max(16, estimatedBodies);
			_bodies = ArrayPool<Body>.Shared.Rent(bodyCapacity);
			_items = ArrayPool<Item>.Shared.Rent(bodyCapacity);
			_scratch = ArrayPool<Item>.Shared.Rent(bodyCapacity);
			_octants = ArrayPool<byte>.Shared.Rent(bodyCapacity);
			_nodes = ArrayPool<Node>.Shared.Rent(Math.Max(64, Math.Min(bodyCapacity * 3, 2_000_000)));
			Build(_root, 0, 0, _minX, _minY, _minZ, _maxX, _maxY, _maxZ, 0);
			NodeCount = 1;
		}

		public Tree(in Vector3D topLeft, in Vector3D bottomRight, double theta)
			: this(topLeft, bottomRight, theta, 256)
		{
		}

		#endregion

		#region Interface

		public bool CollectDiagnostics { get; set; } = true;

		public long TraversalVisitCount
			=> _traversalVisitCount;

		public int MaxDepthReached { get; private set; }

		public int NodeCount { get; private set; }

		public void AddRange(IReadOnlyList<Body> entities)
		{
			var n = entities.Count;
			var total = _itemCount + n;
			EnsureItemCapacity(total);

			var bodies = _bodies;
			var items = _items;

			for(var i = 0; i < n; i++)
			{
				var index = _itemCount + i;
				var body = entities[i];
				var p = body.Position;
				bodies[index] = body;
				ref var item = ref items[index];
				item._x = p.X;
				item._y = p.Y;
				item._z = p.Z;
				item._index = index;
			}

			_itemCount = total;

			// (Re)build topology over all bodies added so far
			NodeCount = 1;
			MaxDepthReached = 0;
			Build(_root, 0, _itemCount, _minX, _minY, _minZ, _maxX, _maxY, _maxZ, 0);
		}

		public void ComputeMassDistribution()
		{
			var nodes = _nodes;
			var items = _items;
			var bodies = _bodies;

			// Children are always allocated after their parent, so a reverse sweep is a valid bottom-up pass
			for(var idx = NodeCount - 1; idx >= 0; idx--)
			{
				ref var n = ref nodes[idx];

				if(n._childCount > 0)
				{
					var mass = 0.0;
					double wx = 0.0,
						   wy = 0.0,
						   wz = 0.0;
					var end = n._first + n._childCount;

					for(var c = n._first; c < end; c++)
					{
						ref var child = ref nodes[c];
						mass += child._mass;
						wx += child._comX * child._mass;
						wy += child._comY * child._mass;
						wz += child._comZ * child._mass;
					}

					SetMass(ref n, mass, wx, wy, wz);
				}
				else if(n._bodyCount == 1)
				{
					ref var item = ref items[n._first];
					n._mass = bodies[item._index].m;
					n._comX = item._x;
					n._comY = item._y;
					n._comZ = item._z;
				}
				else
				{
					// Aggregated leaf (depth limit) or empty root
					var mass = 0.0;
					double wx = 0.0,
						   wy = 0.0,
						   wz = 0.0;
					var end = n._first + n._bodyCount;

					for(var i = n._first; i < end; i++)
					{
						ref var item = ref items[i];
						var m = bodies[item._index].m;
						mass += m;
						wx += item._x * m;
						wy += item._y * m;
						wz += item._z * m;
					}

					if(mass > 0.0)
						SetMass(ref n, mass, wx, wy, wz);
					else
						SetMass(ref n, 0.0, 0.0, 0.0, 0.0);
				}
			}
		}

		public Vector3D CalculateGravity(Body e)
		{
			var stack = GetTraversalStack();
			long visits = 0;
			var acc = Traverse(e.Position, e.r, stack, ref visits);

			if(CollectDiagnostics && visits != 0)
				Interlocked.Add(ref _traversalVisitCount, visits);

			return acc;
		}

		/// <summary>
		/// Calculates and assigns the acceleration of all bodies added to the tree.
		/// Bodies are processed in tree order, so neighboring work items traverse nearly identical paths.
		/// </summary>
		public void CalculateGravityForAllBodies()
		{
			var count = _itemCount;

			if(count == 0)
				return;

			var chunks = (count + _chunkSize - 1) / _chunkSize;

			Parallel.For(0, chunks, chunk =>
									{
										var stack = GetTraversalStack();
										var items = _items;
										var bodies = _bodies;
										var end = Math.Min(count, (chunk + 1) * _chunkSize);
										long visits = 0;

										for(var i = chunk * _chunkSize; i < end; i++)
										{
											ref var item = ref items[i];
											var body = bodies[item._index];
											body.a = Traverse(new(item._x, item._y, item._z), body.r, stack, ref visits);
										}

										if(CollectDiagnostics && visits != 0)
											Interlocked.Add(ref _traversalVisitCount, visits);
									});
		}

		public void Release()
		{
			Array.Clear(_bodies, 0, _itemCount);
			ArrayPool<Body>.Shared.Return(_bodies);
			ArrayPool<Item>.Shared.Return(_items);
			ArrayPool<Item>.Shared.Return(_scratch);
			ArrayPool<byte>.Shared.Return(_octants);
			ArrayPool<Node>.Shared.Return(_nodes);
			_bodies = [];
			_items = [];
			_scratch = [];
			_octants = [];
			_nodes = [];
			_itemCount = 0;
			NodeCount = 0;
		}

		#endregion

		#region Implementation

		private static int[] GetTraversalStack()
		{
#pragma warning disable S2696 // Intentionally sets ThreadStatic field
			return _threadLocalStack ??= new int[_traversalStackSize];
#pragma warning restore S2696
		}

		// Branchless (bit 0 = X>=mid, bit 1 = Y>=mid, bit 2 = Z>=mid); positions are effectively random, so branches would mispredict
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static int GetOctant(in Item item, double midX, double midY, double midZ)
			=> Unsafe.BitCast<bool, byte>(item._x >= midX) |
			   (Unsafe.BitCast<bool, byte>(item._y >= midY) << 1) |
			   (Unsafe.BitCast<bool, byte>(item._z >= midZ) << 2);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		private static void SetMass(ref Node n, double mass, double wx, double wy, double wz)
		{
			n._mass = mass;

			if(mass > 0.0)
			{
				n._comX = wx / mass;
				n._comY = wy / mass;
				n._comZ = wz / mass;
			}
			else
			{
				n._comX = 0.0;
				n._comY = 0.0;
				n._comZ = 0.0;
			}
		}

		private Vector3D Traverse(Vector3D pos, double radius, int[] stack, ref long visits)
		{
			double ax = 0.0,
				   ay = 0.0,
				   az = 0.0;
			var px = pos.X;
			var py = pos.Y;
			var pz = pos.Z;
			var thetaSq = _theta * _theta;
			// For aggregated masses, use body radius * 4 as conservative minimum distance
			var aggregatedMinDistSq = 16.0 * radius * radius;
			var g = IWorld.G;

			// Indices are valid by construction and the stack size is bounded by the depth limit
			ref var nodes = ref MemoryMarshal.GetArrayDataReference(_nodes);
			ref var stackRef = ref MemoryMarshal.GetArrayDataReference(stack);
			var sp = 0;
			Unsafe.Add(ref stackRef, sp++) = _root;
			long localVisits = 0;

			while(sp > 0)
			{
				ref var n = ref Unsafe.Add(ref nodes, Unsafe.Add(ref stackRef, --sp));
				localVisits++;

				var mass = n._mass;

				if(mass <= 0.0)
					continue;

				var dx = px - n._comX;
				var dy = py - n._comY;
				var dz = pz - n._comZ;
				var dist2 = dx * dx + dy * dy + dz * dz;

				if(dist2 <= 0.0)
					continue;

				var childCount = n._childCount;

				if(childCount == 0 ||
				   n._widthSq / dist2 < thetaSq)
				{
					// For single-body leaves use the sum of radii for clamping,
					// for aggregated nodes a conservative estimate based on the body radius
					double minDistSq;

					if(n._bodyRadius >= 0.0)
					{
						var sumR = radius + n._bodyRadius;
						minDistSq = sumR * sumR;
					}
					else
						minDistSq = aggregatedMinDistSq;

					var effectiveDist2 = dist2 < minDistSq
											 ? minDistSq
											 : dist2;
					var effectiveDist = Math.Sqrt(effectiveDist2);
					var invLen3 = 1.0 / (effectiveDist2 * effectiveDist);
					var factor = -g * mass * invLen3;
					ax += factor * dx;
					ay += factor * dy;
					az += factor * dz;
				}
				else
				{
					var child = n._first;

					for(var c = 0; c < childCount; c++)
						Unsafe.Add(ref stackRef, sp++) = child + c;
				}
			}

			visits += localVisits;

			return new(ax, ay, az);
		}

		private void Build(int nodeIdx,
						   int start,
						   int count,
						   double minX,
						   double minY,
						   double minZ,
						   double maxX,
						   double maxY,
						   double maxZ,
						   int depth)
		{
			if(depth > MaxDepthReached)
				MaxDepthReached = depth;

			var widthX = Math.Max(_epsilonSize, maxX - minX);
			var widthY = Math.Max(_epsilonSize, maxY - minY);
			var widthZ = Math.Max(_epsilonSize, maxZ - minZ);
			var width = Math.Max(widthX, Math.Max(widthY, widthZ));

			ref var node = ref _nodes[nodeIdx];
			node._widthSq = width * width;
			node._mass = 0.0;
			node._comX = 0.0;
			node._comY = 0.0;
			node._comZ = 0.0;

			if(count <= 1 ||
			   depth >= _maxDepth ||
			   (widthX <= _epsilonSize && widthY <= _epsilonSize && widthZ <= _epsilonSize))
			{
				// Leaf: single body, empty root or aggregated bodies at the depth limit
				node._first = start;
				node._childCount = 0;
				node._bodyCount = count;
				node._bodyRadius = count == 1
									   ? _bodies[_items[start]._index].r
									   : -1.0;

				return;
			}

			var midX = 0.5 * (minX + maxX);
			var midY = 0.5 * (minY + maxY);
			var midZ = 0.5 * (minZ + maxZ);

			// Count bodies per octant and remember each body's octant for the scatter pass
			var items = _items;
			var octants = _octants;
			var end = start + count;
			Span<int> counts = stackalloc int[8];

			for(var i = start; i < end; i++)
			{
				var octant = GetOctant(items[i], midX, midY, midZ);
				octants[i] = (byte)octant;
				counts[octant]++;
			}

			Span<int> offsets = stackalloc int[8];
			var childCount = 0;
			var offset = start;

			for(var o = 0; o < 8; o++)
			{
				offsets[o] = offset;
				offset += counts[o];
				if(counts[o] > 0)
					childCount++;
			}

			// Stable scatter into octant order (skipped if all bodies fall into the same octant)
			if(childCount > 1)
			{
				var scratch = _scratch;

				for(var i = start; i < end; i++)
					scratch[offsets[octants[i]]++] = items[i];

				Array.Copy(scratch, start, items, start, count);
			}

			// Allocate non-empty children contiguously
			var first = NodeCount;
			EnsureNodeCapacity(first + childCount);
			NodeCount = first + childCount;

			node = ref _nodes[nodeIdx]; // array may have been reallocated
			node._first = first;
			node._childCount = childCount;
			node._bodyCount = 0;
			node._bodyRadius = -1.0;

			var childIdx = first;
			var childStart = start;

			for(var o = 0; o < 8; o++)
			{
				var c = counts[o];

				if(c == 0)
					continue;

				var upperX = (o & 1) != 0;
				var upperY = (o & 2) != 0;
				var upperZ = (o & 4) != 0;

				Build(childIdx++,
					  childStart,
					  c,
					  upperX
						  ? midX
						  : minX,
					  upperY
						  ? midY
						  : minY,
					  upperZ
						  ? midZ
						  : minZ,
					  upperX
						  ? maxX
						  : midX,
					  upperY
						  ? maxY
						  : midY,
					  upperZ
						  ? maxZ
						  : midZ,
					  depth + 1);

				childStart += c;
			}
		}

		private void EnsureItemCapacity(int min)
		{
			if(_items.Length < min)
			{
				var newItems = ArrayPool<Item>.Shared.Rent(Math.Max(min, _items.Length * 2));
				Array.Copy(_items, newItems, _itemCount);
				ArrayPool<Item>.Shared.Return(_items);
				_items = newItems;
			}

			if(_bodies.Length < min)
			{
				var newBodies = ArrayPool<Body>.Shared.Rent(_items.Length);
				Array.Copy(_bodies, newBodies, _itemCount);
				Array.Clear(_bodies, 0, _itemCount);
				ArrayPool<Body>.Shared.Return(_bodies);
				_bodies = newBodies;
			}

			if(_scratch.Length < min)
			{
				ArrayPool<Item>.Shared.Return(_scratch);
				_scratch = ArrayPool<Item>.Shared.Rent(_items.Length);
			}

			if(_octants.Length < min)
			{
				ArrayPool<byte>.Shared.Return(_octants);
				_octants = ArrayPool<byte>.Shared.Rent(_items.Length);
			}
		}

		private void EnsureNodeCapacity(int min)
		{
			if(_nodes.Length >= min)
				return;

			var newNodes = ArrayPool<Node>.Shared.Rent(Math.Max(min, _nodes.Length * 2));
			Array.Copy(_nodes, newNodes, NodeCount);
			ArrayPool<Node>.Shared.Return(_nodes);
			_nodes = newNodes;
		}

		#endregion
	}

	#endregion
}
