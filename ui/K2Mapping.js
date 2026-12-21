Ext.define('CMDBuildUI.view.custompages.K2Mapping.K2Mapping', {
    extend: 'Ext.panel.Panel',
    alias:'widget.k2-mapping',
    mixins:['CMDBuildUI.mixins.CustomPage'],
    layout: 'fit',
    items: [{xtype:'component', autoEl:{tag:'iframe', title:'Настройка кадровой интеграции',
        src:'/cmdbuild/k2cmdb/?admin', style:'border:0;width:100%;height:100%'}}]
});
