using System;
using System.Collections.Generic;

namespace Gravity.SimulationEngine.Implementation.Computations;

/// <summary>
/// Decorator for side-effect free computations: the computation is skipped if neither the bodies nor any of their
/// properties read by the computation (position, mass, radius, absorption) nor the computed accelerations have
/// changed since the last full computation. This is the common case for Leapfrog, whose a(t) equals a(t+dt) of the
/// previous step unless collisions, boundaries or external modifications have changed the state in between.
/// </summary>
internal sealed class Cached : SimulationEngine.IComputation
{
	#region Internal types

	private struct Snapshot
	{
		public Body Body;
		public Vector3D Position;
		public Vector3D Acceleration;
		public double Mass;
		public double Radius;
		public bool IsAbsorbed;
	}

	#endregion

	#region Fields

	private readonly SimulationEngine.IComputation _computation;
	private int _count = -1;
	private Snapshot[] _snapshots = [];

	#endregion

	#region Construction

	public Cached(SimulationEngine.IComputation computation)
		=> _computation = computation;

	#endregion

	#region Implementation of IComputation

	/// <inheritdoc/>
	void SimulationEngine.IComputation.Compute(IWorld world, IReadOnlyList<Body> allBodies, IReadOnlyList<Body> bodiesToUpdate, Diagnostics diagnostics)
	{
		// Only full updates are cached
		if(!ReferenceEquals(allBodies, bodiesToUpdate))
		{
			Invalidate();
			_computation.Compute(world, allBodies, bodiesToUpdate, diagnostics);

			return;
		}

		if(IsUnchanged(allBodies))
			return;

		_computation.Compute(world, allBodies, bodiesToUpdate, diagnostics);
		TakeSnapshot(allBodies);
	}

	#endregion

	#region Implementation

	// Bitwise comparison: exact (distinguishes -0.0 and 0.0) and NaN-safe
	private static bool AreSame(double a, double b)
		=> BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

	private static bool AreSame(Vector3D a, Vector3D b)
		=> AreSame(a.X, b.X) && AreSame(a.Y, b.Y) && AreSame(a.Z, b.Z);

	private void Invalidate()
	{
		if(_count > 0)
			Array.Clear(_snapshots, 0, _count);

		_count = -1;
	}

	private bool IsUnchanged(IReadOnlyList<Body> bodies)
	{
		var n = bodies.Count;

		if(n != _count)
			return false;

		for(var i = 0; i < n; i++)
		{
			var body = bodies[i];
			ref readonly var snapshot = ref _snapshots[i];

			if(!ReferenceEquals(body, snapshot.Body) ||
			   body.IsAbsorbed != snapshot.IsAbsorbed ||
			   !AreSame(body.m, snapshot.Mass) ||
			   !AreSame(body.r, snapshot.Radius) ||
			   !AreSame(body.Position, snapshot.Position) ||
			   !AreSame(body.a, snapshot.Acceleration))
				return false;
		}

		return true;
	}

	private void TakeSnapshot(IReadOnlyList<Body> bodies)
	{
		var n = bodies.Count;

		if(_snapshots.Length < n)
			_snapshots = new Snapshot[n];
		else if(_count > n)
			Array.Clear(_snapshots, n, _count - n);

		for(var i = 0; i < n; i++)
		{
			var body = bodies[i];
			ref var snapshot = ref _snapshots[i];
			snapshot.Body = body;
			snapshot.Position = body.Position;
			snapshot.Acceleration = body.a;
			snapshot.Mass = body.m;
			snapshot.Radius = body.r;
			snapshot.IsAbsorbed = body.IsAbsorbed;
		}

		_count = n;
	}

	#endregion
}
