using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Gravity.SimulationEngine.Implementation.CollisionResolvers;

/// <summary>
/// High-performance collision resolver using a sparse (hashed) uniform spatial grid.
/// Only occupied cells are stored, so memory and time scale with the number of bodies instead of the spatial extent.
/// Positions and radii are cached in compact arrays (bodies sorted by cell) for cache-friendly neighbor scans.
/// A dense occupancy bitmap (one bit per cell) filters neighbor lookups, so the hash table is only queried for occupied cells.
/// Collision candidates are detected in parallel; only flagged bodies are then resolved sequentially in the
/// original order, so results are identical to a purely sequential scan.
/// </summary>
internal sealed class Grid : SimulationEngine.ICollisionResolver
{
	#region Fields

	private const int BitmapOffset = 8;
	private const int EmptySlot = -1;
	private const double MaxBitmapCells = 1L << 27;
	private const double MinDistance = 1e-10;
	private const int ParallelChunkSize = 256;
	private const int ParallelThreshold = 1024;

	// Persistent buffers - reused across frames
	// Per active body (indexed by active slot, ascending body index)
	private bool[] _absorbed = [];
	private Body[] _bodies = [];
	private int[] _cellOf = [];
	private long[] _cx = [];
	private long[] _cy = [];
	private long[] _cz = [];
	private bool[] _needsScan = [];
	private double[] _r = [];
	private double[] _x = [];
	private double[] _y = [];
	private double[] _z = [];

	// Per occupied cell
	private int[] _cellCount = [];
	private int[] _cellFill = [];
	private long[] _cellKeyX = [];
	private long[] _cellKeyY = [];
	private long[] _cellKeyZ = [];
	private int[] _cellStart = [];

	// Per body in cell order
	private int[] _sortedSlot = [];
	private double[] _sortedX = [];
	private double[] _sortedY = [];
	private double[] _sortedZ = [];

	// Open-addressing hash table (cell coordinates -> cell index)
	private int[] _table = [];
	private int _tableMask;
	private int _tableShift;

	// Occupancy bitmap (bit BitmapOffset + linear cell index), all bits are cleared between frames
	private byte[] _bitmap = [];
	private long _cols;
	private long _depths;
	private long _rows;
	private bool _useBitmap;

	#endregion

	#region Implementation of ICollisionResolver

	void SimulationEngine.ICollisionResolver.ResolveCollisions(IWorld world, IReadOnlyList<Body> bodies, Diagnostics diagnostics)
	{
		var n = bodies.Count;

		if(n <= 1)
			return;

		EnsureBodyCapacity(n);

		// Step 1: Collect active bodies and compute bounds
		var activeCount = 0;

		double minX = double.MaxValue,
			   minY = double.MaxValue,
			   minZ = double.MaxValue;
		double maxX = double.MinValue,
			   maxY = double.MinValue,
			   maxZ = double.MinValue;
		double maxRadius = 0;

		for(var i = 0; i < n; i++)
		{
			var body = bodies[i];

			if(body.IsAbsorbed)
				continue;

			var p = body.Position;
			var r = body.r;
			_bodies[activeCount] = body;
			_x[activeCount] = p.X;
			_y[activeCount] = p.Y;
			_z[activeCount] = p.Z;
			_r[activeCount] = r;
			_absorbed[activeCount] = false;
			activeCount++;

			if(p.X < minX)
				minX = p.X;
			if(p.Y < minY)
				minY = p.Y;
			if(p.Z < minZ)
				minZ = p.Z;
			if(p.X > maxX)
				maxX = p.X;
			if(p.Y > maxY)
				maxY = p.Y;
			if(p.Z > maxZ)
				maxZ = p.Z;
			if(r > maxRadius)
				maxRadius = r;
		}

		if(activeCount <= 1)
		{
			Array.Clear(_bodies, 0, activeCount);

			return;
		}

		// Step 2: Compute grid parameters
		var cellSize = Math.Max(1e-9, 2.0 * maxRadius);
		var invCellSize = 1.0 / cellSize;

		minX -= cellSize;
		minY -= cellSize;
		minZ -= cellSize;

		var cols = Math.Max(1L, (long)Math.Ceiling((maxX - minX) * invCellSize) + 2);
		var rows = Math.Max(1L, (long)Math.Ceiling((maxY - minY) * invCellSize) + 2);
		var depths = Math.Max(1L, (long)Math.Ceiling((maxZ - minZ) * invCellSize) + 2);

		// Step 3: Assign bodies to occupied cells and count bodies per cell
		PrepareTable(activeCount);
		var cellCount = 0;

		for(var k = 0; k < activeCount; k++)
		{
			var cx = (long)((_x[k] - minX) * invCellSize);
			var cy = (long)((_y[k] - minY) * invCellSize);
			var cz = (long)((_z[k] - minZ) * invCellSize);
			_cx[k] = cx;
			_cy[k] = cy;
			_cz[k] = cz;

			if((ulong)cx >= (ulong)cols ||
			   (ulong)cy >= (ulong)rows ||
			   (ulong)cz >= (ulong)depths)
			{
				_cellOf[k] = EmptySlot;

				continue;
			}

			var cell = FindOrAddCell(cx, cy, cz, ref cellCount);
			_cellOf[k] = cell;
			_cellCount[cell]++;
		}

		// Step 4: Prefix sum for cell starts and occupancy bitmap
		PrepareGrid(cols, rows, depths);
		var total = 0;

		for(var c = 0; c < cellCount; c++)
		{
			_cellStart[c] = total;
			_cellFill[c] = total;
			total += _cellCount[c];

			if(_useBitmap)
			{
				var bit = GetBitIndex(_cellKeyX[c], _cellKeyY[c], _cellKeyZ[c]);
				_bitmap[bit >> 3] |= (byte)(1 << (int)(bit & 7));
			}
		}

		// Step 5: Sort bodies into cells (stable, i.e. ascending body index within each cell)
		for(var k = 0; k < activeCount; k++)
		{
			var cell = _cellOf[k];

			if(cell < 0)
				continue;

			var pos = _cellFill[cell]++;
			_sortedSlot[pos] = k;
			_sortedX[pos] = _x[k];
			_sortedY[pos] = _y[k];
			_sortedZ[pos] = _z[k];
		}

		// Step 6: Detect bodies having a collision partner with a higher slot (read-only, parallel)
		if(activeCount >= ParallelThreshold)
		{
			var chunks = (activeCount + ParallelChunkSize - 1) / ParallelChunkSize;

			Parallel.For(0, chunks, chunk =>
									{
										var end = Math.Min(activeCount, (chunk + 1) * ParallelChunkSize);

										for(var k = chunk * ParallelChunkSize; k < end; k++)
											_needsScan[k] = HasCollisionCandidate(k);
									});
		}
		else
		{
			for(var k = 0; k < activeCount; k++)
				_needsScan[k] = HasCollisionCandidate(k);
		}

		// Step 7: Resolve collisions sequentially (order matters for chained collisions).
		// Bodies without candidates are skipped; merges re-flag affected bodies (see ResolveBody).
		var elastic = world.ElasticCollisions;

		for(var k = 0; k < activeCount; k++)
		{
			if(_needsScan[k] &&
			   !_absorbed[k])
				ResolveBody(k, elastic);
		}

		if(_useBitmap)
		{
			for(var c = 0; c < cellCount; c++)
				_bitmap[GetBitIndex(_cellKeyX[c], _cellKeyY[c], _cellKeyZ[c]) >> 3] = 0;
		}

		Array.Clear(_bodies, 0, activeCount);
	}

	#endregion

	#region Implementation

	private static void ApplyElasticCollision(Body body1, Body body2, Vector3D normal)
	{
		var m1 = body1.m;
		var m2 = body2.m;
		var v1 = body1.v;
		var v2 = body2.v;

		var relVel = v1 - v2;
		var velAlongNormal = relVel * normal;

		// Only resolve if bodies are approaching
		if(velAlongNormal > 0)
			return;

		// Standard elastic collision impulse formula
		var impulseScalar = -2.0 * velAlongNormal / (1.0 / m1 + 1.0 / m2);
		var impulse = impulseScalar * normal;

		body1.v = v1 + impulse / m1;
		body2.v = v2 - impulse / m2;

		// Note: We intentionally do NOT separate bodies here.
		// Separation adds potential energy without removing kinetic energy,
		// which can cause energy gain over time. The gravity calculation
		// already clamps minimum distance, so close bodies won't cause
		// singularities.
	}

	private static void ApplyMergeCollision(Body body1, Body body2)
	{
		var m1 = body1.m;
		var m2 = body2.m;
		var vMerged = (m1 * body1.v + m2 * body2.v) / (m1 + m2);

		if(m2 > m1)
		{
			body2.Absorb(body1);
			body2.v = vMerged;
		}
		else
		{
			body1.Absorb(body2);
			body1.v = vMerged;
		}
	}

	private static int NextCapacity(int min)
		=> Math.Max(256, (int)BitOperations.RoundUpToPowerOf2((uint)min));

	/// <summary>
	/// Returns whether the body in active slot <paramref name="k"/> overlaps any body with a higher slot (based on the current radii).
	/// </summary>
	private bool HasCollisionCandidate(int k)
	{
		var rows = _rows;
		var depths = _depths;
		var x1 = _x[k];
		var y1 = _y[k];
		var z1 = _z[k];
		var r1 = _r[k];
		var cx = _cx[k];
		var cy = _cy[k];
		var cz = _cz[k];

		for(var dz = -1; dz <= 1; dz++)
		{
			var zz = cz + dz;

			if((ulong)zz >= (ulong)depths)
				continue;

			for(var dy = -1; dy <= 1; dy++)
			{
				var yy = cy + dy;

				if((ulong)yy >= (ulong)rows)
					continue;

				for(var mask = GetRowMask(cx, yy, zz); mask != 0; mask &= mask - 1)
				{
					var dx = BitOperations.TrailingZeroCount(mask) - 1;
					var cell = GetNeighborCell(k, dx, dy, dz, cx + dx, yy, zz);

					if(cell < 0)
						continue;

					var start = _cellStart[cell];
					var end = start + _cellCount[cell];

					for(var pos = start; pos < end; pos++)
					{
						var j = _sortedSlot[pos];

						if(j <= k)
							continue;

						var deltaX = x1 - _sortedX[pos];
						var deltaY = y1 - _sortedY[pos];
						var deltaZ = z1 - _sortedZ[pos];
						var distSq = deltaX * deltaX + deltaY * deltaY + deltaZ * deltaZ;
						var sumRadii = r1 + _r[j];

						if(distSq < sumRadii * sumRadii)
							return true;
					}
				}
			}
		}

		return false;
	}

	/// <summary>
	/// Flags the body in slot <paramref name="k"/> and all bodies in its 27 surrounding cells for a (re-)scan.
	/// </summary>
	private void MarkNeighborhood(int k)
	{
		var rows = _rows;
		var depths = _depths;
		_needsScan[k] = true;

		for(var dz = -1; dz <= 1; dz++)
		{
			var zz = _cz[k] + dz;

			if((ulong)zz >= (ulong)depths)
				continue;

			for(var dy = -1; dy <= 1; dy++)
			{
				var yy = _cy[k] + dy;

				if((ulong)yy >= (ulong)rows)
					continue;

				for(var mask = GetRowMask(_cx[k], yy, zz); mask != 0; mask &= mask - 1)
				{
					var dx = BitOperations.TrailingZeroCount(mask) - 1;
					var cell = GetNeighborCell(k, dx, dy, dz, _cx[k] + dx, yy, zz);

					if(cell < 0)
						continue;

					var start = _cellStart[cell];
					var end = start + _cellCount[cell];

					for(var pos = start; pos < end; pos++)
						_needsScan[_sortedSlot[pos]] = true;
				}
			}
		}
	}

	/// <summary>
	/// Checks the body in active slot <paramref name="k"/> against all bodies with a higher slot in the 27 surrounding cells.
	/// </summary>
	private void ResolveBody(int k, bool elastic)
	{
		var rows = _rows;
		var depths = _depths;
		var x1 = _x[k];
		var y1 = _y[k];
		var z1 = _z[k];
		var cx = _cx[k];
		var cy = _cy[k];
		var cz = _cz[k];

		for(var dz = -1; dz <= 1; dz++)
		{
			var zz = cz + dz;

			if((ulong)zz >= (ulong)depths)
				continue;

			for(var dy = -1; dy <= 1; dy++)
			{
				var yy = cy + dy;

				if((ulong)yy >= (ulong)rows)
					continue;

				for(var mask = GetRowMask(cx, yy, zz); mask != 0; mask &= mask - 1)
				{
					var dx = BitOperations.TrailingZeroCount(mask) - 1;
					var cell = GetNeighborCell(k, dx, dy, dz, cx + dx, yy, zz);

					if(cell < 0)
						continue;

					var start = _cellStart[cell];
					var end = start + _cellCount[cell];

					for(var pos = start; pos < end; pos++)
					{
						var j = _sortedSlot[pos];

						if(j <= k ||
						   _absorbed[j])
							continue;

						var deltaX = x1 - _sortedX[pos];
						var deltaY = y1 - _sortedY[pos];
						var deltaZ = z1 - _sortedZ[pos];
						var distSq = deltaX * deltaX + deltaY * deltaY + deltaZ * deltaZ;
						var sumRadii = _r[k] + _r[j];

						if(distSq >= sumRadii * sumRadii)
							continue;

						var dist = Math.Max(Math.Sqrt(distSq), MinDistance);
						var normal = new Vector3D(deltaX, deltaY, deltaZ) / dist;
						var body1 = _bodies[k];
						var body2 = _bodies[j];

						if(elastic)
						{
							ApplyElasticCollision(body1, body2, normal);

							continue;
						}

						ApplyMergeCollision(body1, body2);
						_r[k] = body1.r;
						_r[j] = body2.r;
						_absorbed[k] = body1.IsAbsorbed;
						_absorbed[j] = body2.IsAbsorbed;

						if(_absorbed[k])
						{
							// Body j has grown: its own pairs and the pairs of all lower-slot neighbors with j
							// may now overlap. An absorbed body takes part in no further collisions.
							MarkNeighborhood(j);

							return;
						}

						// Body k has grown: its remaining pairs are checked by this scan with the updated radius;
						// higher-slot bodies never check pairs with lower slots, so nothing else must be re-flagged.
					}
				}
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private long GetBitIndex(long x, long y, long z)
		=> BitmapOffset + (z * _rows + y) * _cols + x;

	/// <summary>
	/// Returns a 3-bit mask of the cells <c>cx - 1</c> (bit 0) to <c>cx + 1</c> (bit 2) in the given row that are
	/// within the grid and (if the occupancy bitmap is in use) occupied.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private uint GetRowMask(long cx, long yy, long zz)
	{
		var cols = (ulong)_cols;
		var valid = ((ulong)(cx - 1) < cols ? 1u : 0u) | ((ulong)cx < cols ? 2u : 0u) | ((ulong)(cx + 1) < cols ? 4u : 0u);

		if(!_useBitmap ||
		   valid == 0)
			return valid;

		var bit = GetBitIndex(cx - 1, yy, zz);
		var index = (nint)(bit >> 3);
		var bits = (_bitmap[index] | (_bitmap[index + 1] << 8)) >> (int)(bit & 7);

		return (uint)bits & valid;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int GetNeighborCell(int k, int dx, int dy, int dz, long xx, long yy, long zz)
		=> (dx | dy | dz) == 0
			   ? _cellOf[k]
			   : FindCell(xx, yy, zz);

	private void PrepareGrid(long cols, long rows, long depths)
	{
		_cols = cols;
		_depths = depths;
		_rows = rows;

		var cells = (double)cols * rows * depths;
		_useBitmap = cells <= MaxBitmapCells;

		if(!_useBitmap)
			return;

		// Padding: one byte in front (BitmapOffset) and two bytes behind for neighbor reads beyond the grid
		var size = (int)((BitmapOffset + (long)cells + 7) / 8) + 2;

		if(_bitmap.Length < size)
			_bitmap = new byte[NextCapacity(size)];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int GetTableIndex(long x, long y, long z)
	{
		var h = (ulong)x * 0x9E3779B97F4A7C15UL ^ (ulong)y * 0xC2B2AE3D27D4EB4FUL ^ (ulong)z * 0x165667B19E3779F9UL;
		h ^= h >> 32;
		h *= 0x9E3779B97F4A7C15UL;

		return (int)(h >> _tableShift);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int FindCell(long x, long y, long z)
	{
		var idx = GetTableIndex(x, y, z);

		while(true)
		{
			var cell = _table[idx];

			if(cell == EmptySlot ||
			   (_cellKeyX[cell] == x && _cellKeyY[cell] == y && _cellKeyZ[cell] == z))
				return cell;

			idx = (idx + 1) & _tableMask;
		}
	}

	private int FindOrAddCell(long x, long y, long z, ref int cellCount)
	{
		var idx = GetTableIndex(x, y, z);

		while(true)
		{
			var cell = _table[idx];

			if(cell == EmptySlot)
			{
				cell = cellCount++;
				_table[idx] = cell;
				_cellKeyX[cell] = x;
				_cellKeyY[cell] = y;
				_cellKeyZ[cell] = z;
				_cellCount[cell] = 0;

				return cell;
			}

			if(_cellKeyX[cell] == x &&
			   _cellKeyY[cell] == y &&
			   _cellKeyZ[cell] == z)
				return cell;

			idx = (idx + 1) & _tableMask;
		}
	}

	private void PrepareTable(int activeCount)
	{
		// Load factor <= 0.5 keeps probe sequences short
		var size = NextCapacity(2 * activeCount);

		if(_table.Length < size)
			_table = new int[size];

		size = _table.Length;
		_table.AsSpan().Fill(EmptySlot);
		_tableMask = size - 1;
		_tableShift = 64 - BitOperations.Log2((uint)size);
	}

	private void EnsureBodyCapacity(int bodyCount)
	{
		if(_x.Length >= bodyCount)
			return;

		var size = NextCapacity(bodyCount);

		_absorbed = new bool[size];
		_bodies = new Body[size];
		_cellOf = new int[size];
		_cx = new long[size];
		_cy = new long[size];
		_cz = new long[size];
		_needsScan = new bool[size];
		_r = new double[size];
		_x = new double[size];
		_y = new double[size];
		_z = new double[size];

		_cellCount = new int[size];
		_cellFill = new int[size];
		_cellKeyX = new long[size];
		_cellKeyY = new long[size];
		_cellKeyZ = new long[size];
		_cellStart = new int[size];

		_sortedSlot = new int[size];
		_sortedX = new double[size];
		_sortedY = new double[size];
		_sortedZ = new double[size];
	}

	#endregion
}
