// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using osu.Framework.Graphics.Transforms;
using osu.Framework.Layout;
using osu.Framework.Utils;
using osuTK;

namespace osu.Framework.Graphics.Containers
{
    /// <summary>
    /// A container that can be used to fluently arrange its children.
    /// </summary>
    public abstract partial class FlowContainer<T> : Container<T>
        where T : Drawable
    {
        internal event Action OnLayout;

        private static readonly ConcurrentDictionary<Type, bool> custom_flowing_children_cache = new ConcurrentDictionary<Type, bool>();
        private static readonly Comparison<Drawable> child_id_comparison = static (a, b) => a.ChildID.CompareTo(b.ChildID);

        private readonly bool hasCustomFlowingChildren;

        private List<Drawable> baseFlowingChildren;
        private List<Drawable> layoutFlowingChildren;
        private List<Vector2> layoutPositionsBuffer;

        private Comparison<Drawable> flowingChildComparison;
        private bool hasCustomLayoutPositions;
        private bool inPerformLayout;
        private bool baseFlowingChildrenUsed;

        protected FlowContainer()
        {
            hasCustomFlowingChildren = custom_flowing_children_cache.GetOrAdd(GetType(), static t =>
            {
                var getter = t.GetProperty(nameof(FlowingChildren))?.GetMethod;
                return getter != null && getter.DeclaringType != getter.GetBaseDefinition().DeclaringType;
            });

            AddLayout(layout);
            AddLayout(childLayout);
        }

        /// <summary>
        /// The easing that should be used when children are moved to their position in the layout.
        /// </summary>
        public Easing LayoutEasing
        {
            get => AutoSizeEasing;
            set => AutoSizeEasing = value;
        }

        /// <summary>
        /// The time it should take to move a child from its current position to its new layout position.
        /// </summary>
        public float LayoutDuration
        {
            get => AutoSizeDuration * 2;
            set => AutoSizeDuration = value / 2;
        }

        private Vector2 maximumSize;

        /// <summary>
        /// Optional maximum dimensions for this container. Note that the meaning of this value can change
        /// depending on the implementation.
        /// </summary>
        public Vector2 MaximumSize
        {
            get => maximumSize;
            set
            {
                if (maximumSize == value) return;

                maximumSize = value;
                Invalidate(Invalidation.DrawSize);
            }
        }

        private readonly LayoutValue layout = new LayoutValue(Invalidation.DrawSize);
        private readonly LayoutValue childLayout = new LayoutValue(Invalidation.RequiredParentSizeToFit | Invalidation.Presence, InvalidationSource.Child);

        protected override bool RequiresChildrenUpdate => base.RequiresChildrenUpdate || !layout.IsValid;

        /// <summary>
        /// Invoked when layout should be invalidated.
        /// </summary>
        protected internal void InvalidateLayout() => layout.Invalidate();

        private readonly Dictionary<Drawable, float> layoutChildren = new Dictionary<Drawable, float>();

        protected override void AddInternal(Drawable drawable)
        {
            layoutChildren.Add(drawable, 0f);
            // we have to ensure that the layout gets invalidated since Adding or Removing a child will affect the layout. The base class will not invalidate
            // if we are set to AutoSizeAxes.None, but even in that situation, the layout can and often does change when children are added/removed.
            InvalidateLayout();
            base.AddInternal(drawable);
        }

        protected internal override bool RemoveInternal(Drawable drawable, bool disposeImmediately)
        {
            layoutChildren.Remove(drawable);
            // we have to ensure that the layout gets invalidated since Adding or Removing a child will affect the layout. The base class will not invalidate
            // if we are set to AutoSizeAxes.None, but even in that situation, the layout can and often does change when children are added/removed.
            InvalidateLayout();

            return base.RemoveInternal(drawable, disposeImmediately);
        }

        protected internal override void ClearInternal(bool disposeChildren = true)
        {
            layoutChildren.Clear();
            hasCustomLayoutPositions = false;
            // we have to ensure that the layout gets invalidated since Adding or Removing a child will affect the layout. The base class will not invalidate
            // if we are set to AutoSizeAxes.None, but even in that situation, the layout can and often does change when children are added/removed.
            InvalidateLayout();
            base.ClearInternal(disposeChildren);
        }

        /// <summary>
        /// Changes the position of the drawable in the layout. A higher position value means the drawable will be processed later (that is, the drawables with the lowest position appear first, and the drawable with the highest position appear last).
        /// For example, the drawable with the lowest position value will be the left-most drawable in a horizontal <see cref="FillFlowContainer{T}"/> and the drawable with the highest position value will be the right-most drawable in a horizontal <see cref="FillFlowContainer{T}"/>.
        /// </summary>
        /// <param name="drawable">The drawable whose position should be changed, must be a child of this container.</param>
        /// <param name="newPosition">The new position in the layout the drawable should have.</param>
        public void SetLayoutPosition(Drawable drawable, float newPosition)
        {
            if (!layoutChildren.ContainsKey(drawable))
                throw new InvalidOperationException($"Cannot change layout position of drawable which is not contained within this {nameof(FlowContainer<>)}.");

            layoutChildren[drawable] = newPosition;

            if (newPosition != 0f)
                hasCustomLayoutPositions = true;

            InvalidateLayout();
        }

        /// <summary>
        /// Inserts a new drawable at the specified layout position.
        /// </summary>
        /// <param name="position">The layout position of the new child.</param>
        /// <param name="drawable">The drawable to be inserted.</param>
        public void Insert(int position, T drawable)
        {
            Add(drawable);
            SetLayoutPosition(drawable, position);
        }

        /// <summary>
        /// Gets the position of the drawable in the layout. A higher position value means the drawable will be processed later (that is, the drawables with the lowest position appear first, and the drawable with the highest position appear last).
        /// For example, the drawable with the lowest position value will be the left-most drawable in a horizontal <see cref="FillFlowContainer{T}"/> and the drawable with the highest position value will be the right-most drawable in a horizontal <see cref="FillFlowContainer{T}"/>.
        /// </summary>
        /// <param name="drawable">The drawable whose position should be retrieved, must be a child of this container.</param>
        /// <returns>The position of the drawable in the layout.</returns>
        public float GetLayoutPosition(Drawable drawable)
        {
            if (!layoutChildren.TryGetValue(drawable, out float value))
                throw new InvalidOperationException($"Cannot get layout position of drawable which is not contained within this {nameof(FlowContainer<>)}.");

            return value;
        }

        protected override bool UpdateChildrenLife()
        {
            bool changed = base.UpdateChildrenLife();

            if (changed)
                InvalidateLayout();

            return changed;
        }

        private Comparison<Drawable> getFlowingChildComparison() => flowingChildComparison ??= (a, b) =>
        {
            int cmp = layoutChildren[a].CompareTo(layoutChildren[b]);
            return cmp != 0 ? cmp : a.ChildID.CompareTo(b.ChildID);
        };

        private void populateBaseFlowingChildren(List<Drawable> target)
        {
            target.Clear();

            var alive = AliveInternalChildren;
            int count = alive.Count;
            if (count == 0)
                return;

            bool needsSort = hasCustomLayoutPositions;
            ulong lastChildId = 0;

            for (int i = 0; i < count; i++)
            {
                Drawable d = alive[i];
                if (!d.IsPresent)
                    continue;

                if (!needsSort && d.ChildID < lastChildId)
                    needsSort = true;

                lastChildId = d.ChildID;
                target.Add(d);
            }

            if (needsSort && target.Count > 1)
                target.Sort(hasCustomLayoutPositions ? getFlowingChildComparison() : child_id_comparison);
        }

        /// <summary>
        /// Gets the children that appear in the flow of this <see cref="FlowContainer{T}"/> in the order in which they are processed within the flowing layout.
        /// </summary>
        public virtual IEnumerable<Drawable> FlowingChildren
        {
            get
            {
                if (inPerformLayout && !baseFlowingChildrenUsed)
                {
                    baseFlowingChildrenUsed = true;
                    baseFlowingChildren ??= new List<Drawable>();
                    populateBaseFlowingChildren(baseFlowingChildren);
                    return baseFlowingChildren;
                }

                var result = new List<Drawable>(AliveInternalChildren.Count);
                populateBaseFlowingChildren(result);
                return result;
            }
        }

        protected abstract IEnumerable<Vector2> ComputeLayoutPositions();

        internal virtual bool SupportsDirectLayout => false;

        internal virtual void ComputeLayoutPositionsDirect(List<Drawable> flowingChildren, List<Vector2> positions) =>
            throw new NotSupportedException();

        private void applyLayoutPosition(Drawable drawable, Vector2 pos)
        {
            Debug.Assert(drawable != null);

            if (drawable.RelativePositionAxes != Axes.None)
                throw new InvalidOperationException($"A flow container cannot contain a child with relative positioning (it is {drawable.RelativePositionAxes}).");

            FlowTransform existingTransform = null;
            var transforms = drawable.GetTransformsForTargetMember(FlowTransform.TARGET_MEMBER);

            if (transforms != null)
            {
                for (int i = 0; i < transforms.Count; i++)
                {
                    if (transforms[i] is FlowTransform flowTransform)
                    {
                        existingTransform = flowTransform;
                        break;
                    }
                }
            }

            Vector2 currentTargetPos = existingTransform?.EndValue ?? drawable.Position;

            if (Precision.AlmostEquals(currentTargetPos, pos)) return;

            if (LayoutDuration > 0)
                drawable.TransformTo(drawable.PopulateTransform(new FlowTransform { Rewindable = false }, pos, LayoutDuration, LayoutEasing));
            else
            {
                if (existingTransform != null) drawable.ClearTransforms(false, FlowTransform.TARGET_MEMBER);
                drawable.Position = pos;
            }
        }

        private void performLayout()
        {
            OnLayout?.Invoke();

            if (Children.Count == 0)
                return;

            if (SupportsDirectLayout)
            {
                var flowingChildren = layoutFlowingChildren ??= new List<Drawable>();
                var positions = layoutPositionsBuffer ??= new List<Vector2>();

                try
                {
                    if (!hasCustomFlowingChildren)
                        populateBaseFlowingChildren(flowingChildren);
                    else
                    {
                        flowingChildren.Clear();
                        baseFlowingChildrenUsed = false;
                        inPerformLayout = true;

                        try
                        {
                            foreach (var d in FlowingChildren)
                                flowingChildren.Add(d);
                        }
                        finally
                        {
                            inPerformLayout = false;
                            baseFlowingChildren?.Clear();
                        }
                    }

                    ComputeLayoutPositionsDirect(flowingChildren, positions);

                    if (positions.Count != flowingChildren.Count)
                    {
                        throw new InvalidOperationException(
                            $"{GetType().FullName}.{nameof(ComputeLayoutPositions)} returned a total of {positions.Count} positions for {flowingChildren.Count} children. {nameof(ComputeLayoutPositions)} must return 1 position per child.");
                    }

                    for (int i = 0; i < flowingChildren.Count; i++)
                        applyLayoutPosition(flowingChildren[i], positions[i]);
                }
                finally
                {
                    flowingChildren.Clear();
                    positions.Clear();
                }

                return;
            }

            int processedCount = 0;

            using (IEnumerator<Vector2> positionEnumerator = ComputeLayoutPositions().GetEnumerator())
            using (IEnumerator<Drawable> drawableEnumerator = FlowingChildren.GetEnumerator())
            {
                while (true)
                {
                    bool nextPos = positionEnumerator.MoveNext();
                    bool nextDrawable = drawableEnumerator.MoveNext();

                    if (nextPos != nextDrawable)
                    {
                        throw new InvalidOperationException(
                            $"{GetType().FullName}.{nameof(ComputeLayoutPositions)} returned a total of {processedCount} positions for {FlowingChildren.Count()} children. {nameof(ComputeLayoutPositions)} must return 1 position per child.");
                    }

                    // at this point we only need to check one of the two iterators (due to the conditional directly above).
                    if (!nextPos)
                        return;

                    processedCount++;
                    applyLayoutPosition(drawableEnumerator.Current, positionEnumerator.Current);
                }
            }
        }

        protected override void UpdateAfterChildren()
        {
            base.UpdateAfterChildren();

            if (!childLayout.IsValid)
                InvalidateLayout();

            if (!layout.IsValid)
            {
                performLayout();

                layout.Validate();
                // It's important to only validate childLayout after performLayout() is called to ensure it doesn't get re-invalidated.
                childLayout.Validate();
            }
        }

        private class FlowTransform : TransformCustom<Vector2, Drawable>
        {
            public const string TARGET_MEMBER = nameof(Position);

            public FlowTransform()
                : base(TARGET_MEMBER)
            {
            }
        }
    }
}
