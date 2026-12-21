/* Infirmary Integrated
 * Step changes carry recent physiology events from the step being left to the one being entered.
 */

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using II;

namespace IITest {

    [TestClass]
    public class StepChange {

        /* Going back and forth between two steps must not double their event lists */
        [TestMethod]
        public async Task CarryEvents_DoesNotDuplicate () {
            Physiology a = new (new II.Timer ()), b = new (new II.Timer ());
            for (int i = 0; i < 50; i++)
                await a.OnPhysiologyEvent (Physiology.PhysiologyEventTypes.Cardiac_Baseline, null);

            for (int i = 0; i < 20; i++) {
                b.CarryEventsFrom (a);
                a.CarryEventsFrom (b);
            }

            /* A Physiology holds a few events of its own from construction, so compare, don't count */
            CollectionAssert.AreEquivalent (a.ListPhysiologyEvents, b.ListPhysiologyEvents);
            Assert.AreEqual (a.ListPhysiologyEvents.Count, a.ListPhysiologyEvents.Distinct ().Count ());
            Assert.IsTrue (a.ListPhysiologyEvents.Count < 100);
        }

        /* The timer thread keeps adding events while a step change copies them.
         * The writer is capped: an unbounded one fills memory in seconds. */
        [TestMethod]
        [Timeout (30000)]
        public void CarryEvents_SurvivesEventsArrivingMeanwhile () {
            Physiology a = new (new II.Timer ()), b = new (new II.Timer ());

            Task writer = Task.Run (async () => {
                for (int i = 0; i < 20000; i++)
                    await a.OnPhysiologyEvent (Physiology.PhysiologyEventTypes.Cardiac_Baseline, null);
            });

            while (!writer.IsCompleted)
                b.CarryEventsFrom (a);

            writer.Wait ();
            b.CarryEventsFrom (a);
            Assert.AreEqual (b.ListPhysiologyEvents.Count, b.ListPhysiologyEvents.Distinct ().Count ());     // Nothing carried twice
            Assert.IsFalse (a.ListPhysiologyEvents.Except (b.ListPhysiologyEvents).Any ());                 // Nothing left behind
        }
    }
}
