Ext.define('CMDBuildUI.view.widgets.custom.K2ResourceTransfer.K2ResourceTransfer', {
    extend: 'Ext.panel.Panel',
    alias: 'widget.k2-resource-transfer',
    mixins: ['CMDBuildUI.view.widgets.Mixin'],
    layout: 'fit',
    config: { target: null, widget: null, formMode: null },
    items: [{xtype:'component', autoEl:{tag:'iframe', title:'Перепривязать ресурсы',
        style:'border:0;width:100%;height:100%'}}],
    listeners: {
        afterrender: function (view) {
            var frame = view.down('component').getEl().dom;
            function receive(event) {
                if (event.origin !== location.origin || event.source !== frame.contentWindow || !event.data) return;
                if (event.data.action !== 'k2-ready') return;
                var target = view.getTarget() || view.lookupViewModel().get('theTarget');
                if (!target) return;
                frame.contentWindow.postMessage({action:'k2-card', className:target.get('_type'),
                    id:target.phantom ? null : target.getId(), dirty:!!target.dirty}, location.origin);
            }
            window.addEventListener('message', receive);
            view.on('destroy', function(){ window.removeEventListener('message',receive); });
            frame.src = '/cmdbuild/k2cmdb/?resources';
        }
    }
});
