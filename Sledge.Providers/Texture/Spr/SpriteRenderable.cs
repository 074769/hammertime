using Sledge.Rendering.Engine;
using Sledge.Rendering.Interfaces;
using Sledge.Rendering.Pipelines;
using Sledge.Rendering.Renderables;
using Sledge.Rendering.Viewports;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Sledge.Rendering.Cameras;
using Sledge.Rendering.Primitives;
using Sledge.Rendering.Resources;
using Veldrid;
using Buffer = Sledge.Rendering.Resources.Buffer;
using Sledge.Providers.Model.Mdl10;

namespace Sledge.Providers.Texture.Spr
{
	public class SpriteRenderable : IModelRenderable
	{
		public IModel Model { get; } = null;
		private readonly Rendering.Resources.Texture _texture;
		private ResourceLayout _uvLayout;
		private DeviceBuffer _uvBuffer;
		private ResourceSet _uvProjectionSet;
		private readonly TextureItem _textureItem;
		private Buffer _buffer;
		private double _interframePercent;
		public Vector3 Origin
		{
			get => _location.Location;
			set => _location.Location = value;
		}
		public Vector3 Angles { get; set; }

		/// <summary>How this sprite billboards in the 3D viewport. Defaults to Parallel
		/// (always face the camera) and is otherwise taken from the .spr file's own header,
		/// same as the engine would use it.</summary>
		public SpriteOrientation Orientation { get; set; } = SpriteOrientation.Parallel;
		public int Sequence { get; set; }
		public int Framerate { get; set; } = 10;
		public float Scale { get; set; } = 1;
		public Vector4 Tint { get; set; } = Vector4.One;
		public VertexFlags Flags { get; set; }
		public int SkinId {get;set;}
		public int BodyGroup { get; set; }

		private SpriteLocation _location = new SpriteLocation();
		private long _lastFrameTime;

		// What was last written to this sprite's own buffers, so unchanged sprites skip the uploads.
		private bool _uvWritten;
		private BillboardUV _lastUv;
		private bool _vertexWritten;
		private Vector3 _lastOrigin;
		private Vector3 _lastNormal;
		private Vector4 _lastTint;

		public SpriteRenderable(Rendering.Resources.Texture texture, TextureItem item)
		{
			_texture = texture ?? new Rendering.Resources.Texture();
			_textureItem = item;
			Model = texture == null ? null : new MdlModel(null);
			if (item?.Orientation != null) Orientation = item.Orientation.Value;
		}

		public void CreateResources(EngineInterface engine, RenderContext context)
		{
			_uvLayout = context.Device.ResourceFactory.CreateResourceLayout(new ResourceLayoutDescription(
				new ResourceLayoutElementDescription("UVS", ResourceKind.UniformBuffer, ShaderStages.Geometry)));
			_uvBuffer = context.Device.ResourceFactory.CreateBuffer(
				new BufferDescription((uint)Unsafe.SizeOf<BillboardUV>(), BufferUsage.UniformBuffer)
			);

			_uvProjectionSet = context.Device.ResourceFactory.CreateResourceSet(
				new ResourceSetDescription(_uvLayout, _uvBuffer)
			);
			context.Device.UpdateBuffer(_uvBuffer, 0, new BillboardUV
			{
				FrameCount = 1,
				CurrentFrame = 0,
				Orientation = (float) Orientation,
				Angles = Angles
			});
			_buffer = Engine.Interface.CreateBuffer();
			_uvWritten = false;
			_vertexWritten = false;
		}

		public void DestroyResources()
		{
			_uvProjectionSet?.Dispose();
			_uvBuffer = null;
		}

		public void Dispose()
		{
			//
		}

		public (Vector3, Vector3) GetBoundingBox()
		{
			throw new NotImplementedException();
		}

		public IEnumerable<ILocation> GetLocationObjects(IPipeline pipeline, IViewport viewport)
		{
			// Generous: the quad is at most the full texture size from its origin. Unknown textures are never culled.
			_location.Radius = _textureItem == null ? float.MaxValue : 1.5f * System.Math.Max(_textureItem.Width, _textureItem.Height) * Scale;
			yield return _location;
		}

		public Matrix4x4 GetModelTransformation()
		{
			throw new NotImplementedException();
		}

		public void Render(RenderContext context, IPipeline pipeline, IViewport viewport, CommandList cl)
		{
			if (_uvBuffer == null) return;
			if (_texture.IsDisposed) return; // released by Reload Textures, waiting for the sprite to be rebuilt
			var frameCount = _texture == null ? 1 : (float)_texture.FrameCount;

			var uv = new BillboardUV
			{
				FrameCount = frameCount,
				CurrentFrame = (float)(Sequence % frameCount),
				Orientation = (float) Orientation,
				Angles = Angles,
			};

			if (!_uvWritten || !SameUv(uv, _lastUv))
			{
				cl.UpdateBuffer(_uvBuffer, 0, uv);
				_lastUv = uv;
				_uvWritten = true;
			}
			cl.SetGraphicsResourceSet(1, _uvProjectionSet);

			var normal = new Vector3(_textureItem.Width * Scale, _textureItem.Height * Scale, 0);
			if (!_vertexWritten || _lastOrigin != Origin || _lastNormal != normal || _lastTint != Tint)
			{
				_buffer.Update(
					new[]
					{
						new VertexStandard
						{
							Position = Origin, Normal = new Vector3(_textureItem.Width * Scale, _textureItem.Height * Scale, 0),
							Colour = Vector4.One, Tint = Tint, Flags = VertexFlags.None
						}
					},
					new[] { 0u }
				);
				_lastOrigin = Origin;
				_lastNormal = normal;
				_lastTint = Tint;
				_vertexWritten = true;
			}
			_buffer.Bind(cl, 0);


			_texture.BindTo(cl, 2);

			cl.DrawIndexed((uint)_buffer.IndexCount, 1, 0, 0, 0);
		}

		public void Render(RenderContext context, IPipeline pipeline, IViewport viewport, CommandList cl,
			ILocation locationObject)
		{
			// Per-location rendering just draws the sprite at its own origin - the UV/orientation
			// buffer update above already covers everything this overload needs.
			Render(context, pipeline, viewport, cl);
		}

		private static bool SameUv(BillboardUV a, BillboardUV b)
		{
			return a.FrameCount == b.FrameCount
				&& a.CurrentFrame == b.CurrentFrame
				&& a.Orientation == b.Orientation
				&& a.Angles == b.Angles;
		}

		public bool ShouldRender(IPipeline pipeline, IViewport viewport)
		{
			if (pipeline.Type == PipelineType.BillboardAlpha)
			{
				return viewport.Camera.Type == CameraType.Perspective;
			}

			return false;
		}

		public void Update(long frame)
		{
			if (Framerate <= 0)
			{
				_lastFrameTime = frame; // Still update the last frame time to avoid drift
				return;
			}

			double targetFrameTime = 1000.0 / Framerate;
			double diff = frame - _lastFrameTime;
			_interframePercent += diff / targetFrameTime;

			int skip = (int)_interframePercent;
			_interframePercent -= skip;

			Sequence = (Sequence + skip) % _texture.FrameCount;

			_lastFrameTime = frame;
		}

		public class SpriteLocation : IBoundedLocation
		{
			public Vector3 Location { get; set; }
			public float Radius { get; set; } = float.MaxValue;
		}
	}
}