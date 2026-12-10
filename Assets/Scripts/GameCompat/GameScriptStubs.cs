// Empty stand-ins for Alice Gear Aegis game scripts that are serialized on effect, part and stage prefabs.
// Their namespaces and class names must match the game's Assembly-CSharp exactly so Unity binds the component
// instead of logging "The referenced script ... is missing!" for every load. They hold no data and do nothing.
// (Scripts the bundle records only as "Unknown" cannot be stubbed this way.)
using UnityEngine;

namespace Common
{
    public class EffectBody : MonoBehaviour { }
    public class OneShotEffectPlayer : MonoBehaviour { }
    public class EffectDataCluster : MonoBehaviour { }
    public class PostFxCmpSwitcher : MonoBehaviour { }
}

namespace Common.Avatar
{
    public class PrefabSkinMeshs : MonoBehaviour { }
}

namespace Common.Fx
{
    public class LutTexDirtyLoader : MonoBehaviour { }
}

namespace Core.SafeArea
{
    public class AutoSafeAreaCamera : MonoBehaviour { }
}

namespace Fx
{
    public class PostFxLUT : MonoBehaviour { }
}

namespace Kino
{
    public class Bloom : MonoBehaviour { }
}

namespace Scenario.Home
{
    public class DresserRoom : MonoBehaviour { }
    public class CollaboNodeManager : MonoBehaviour { }
}

namespace PageCommon
{
    public class ScenarioNode : MonoBehaviour { }
    public class NodeAccessor : MonoBehaviour { }
}

namespace Pages.Frame.HomeTop
{
    public class JukeboxAnimCtrl : MonoBehaviour { }
}

namespace Pages.Frame.HomeTop.CameraCtrl
{
    public class DressView : MonoBehaviour { }
    public class FxCamera : MonoBehaviour { }
    public class MirrorCamera : MonoBehaviour { }
}

namespace Pages.Frame.HomeTop.Drone
{
    public class Handler : MonoBehaviour { }
}
